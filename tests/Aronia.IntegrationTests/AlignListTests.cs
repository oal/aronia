using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// entries.alignList and turning [Matched] on for existing lists (issue 826 part 4): aligning one entry's languages in
/// one matched list and layer, keeping each language's texts, checkpointing what is lost, and the schema plan's
/// refusal when languages differ.
/// </summary>
public sealed partial class AlignListTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Input(string key, string? label, string? name = null) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject
        {
            ["label"] = label,
            ["name"] = name ?? "inv-" + key,
            ["options"] = new JsonArray(),
            ["choices"] = new JsonArray(),
            ["detail"] = null,
            ["extra"] = null,
            ["fixed"] = new JsonArray(),
            ["tag"] = null,
            ["fixedTag"] = null,
            ["shared"] = null,
            ["secret"] = null,
            ["legacy"] = null,
            ["fixedOptions"] = new JsonArray(),
        },
    };

    private static JsonObject Note(string key, string? text) => new()
    {
        ["key"] = key,
        ["type"] = "formNote",
        ["fields"] = new JsonObject { ["text"] = text, ["code"] = null },
    };

    private static JsonObject Field(JsonObject manifest, string type, string key) =>
        (JsonObject)SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray().Single(f => (string?)f!["key"] == key)!;

    private static JsonArray Items(params JsonObject[] items) => new([.. items.Select(i => (JsonNode?)i.DeepClone())]);

    private static JsonArray Inputs(JsonNode entry, string field = "inputs") => entry["fields"]![field]!.AsArray();

    private static List<string?> Keys(JsonNode entry, string field = "inputs") => [.. Inputs(entry, field).Select(i => (string?)i!["key"])];

    private static JsonObject Item(JsonNode entry, string key, string field = "inputs") => Inputs(entry, field).OfType<JsonObject>().Single(i => (string?)i["key"] == key);

    private static string? Label(JsonNode entry, string key, string field = "inputs") => (string?)Item(entry, key, field)["fields"]!["label"];

    private static string? Name(JsonNode entry, string key, string field = "inputs") => (string?)Item(entry, key, field)["fields"]!["name"];

    private static Task<string> CreateFormAsync(AroniaTestHost host, params JsonObject[] en) => CreateFormInAsync(host, "inputs", en);

    private static async Task<string> CreateFormInAsync(AroniaTestHost host, string field, JsonObject[] en)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["title"] = "Form", [field] = Items(en) },
        })).Expect(HttpStatusCode.Created);
        return (string)created.Json["entry"]!["id"]!;
    }

    private static Task<Reply> AddLocaleAsync(AroniaTestHost host, string entry, string locale, string? from = null, JsonObject? fields = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["target"] = "shared" };
        if (from is not null) body["from"] = from;
        if (fields is not null) body["fields"] = fields;
        return host.Authoring.PostJson($"entries/{entry}/locales", body);
    }

    private static async Task<string> FormWithLanguagesAsync(AroniaTestHost host, JsonObject[] en, JsonObject[] nb, string field = "inputs")
    {
        var id = await CreateFormInAsync(host, field, en);
        (await AddLocaleAsync(host, id, "nb", "en", new JsonObject { ["title"] = "Skjema" })).Expect(HttpStatusCode.Created);
        await SetDraftListAsync(host, id, "nb", Items(nb), field: field);
        return id;
    }

    private static async Task SetDraftListAsync(AroniaTestHost host, string entry, string locale, JsonArray list, string? changeset = null, string field = "inputs")
    {
        if (changeset is null)
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.drafts SET data = jsonb_set(data, '{{{field}}}', $1::jsonb) WHERE entry_id = $2 AND locale = $3 AND changeset_id IS NULL",
                list.ToJsonString(), Guid.Parse(entry), locale);
        }
        else if (Aronia.TestStorage.SqliteTestStorage.Selected)
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.drafts SET data = jsonb_set(data, '{{{field}}}', $1::jsonb), changed_fields = $5 WHERE entry_id = $2 AND locale = $3 AND changeset_id = $4",
                list.ToJsonString(), Guid.Parse(entry), locale, Guid.Parse(changeset), $"[\"title\",\"{field}\"]");
        }
        else
        {
            await Database.ExecuteAsync(host,
                $"UPDATE aronia.drafts SET data = jsonb_set(data, '{{{field}}}', $1::jsonb), changed_fields = ARRAY['title', '{field}'] WHERE entry_id = $2 AND locale = $3 AND changeset_id = $4",
                list.ToJsonString(), Guid.Parse(entry), locale, Guid.Parse(changeset));
        }
    }

    private static Task SetPublishedListAsync(AroniaTestHost host, string entry, string locale, JsonArray list, string field = "inputs") =>
        Database.ExecuteAsync(host,
            $"UPDATE aronia.versions SET data = jsonb_set(data, '{{{field}}}', $1::jsonb) WHERE entry_id = $2 AND locale = $3 AND id = (SELECT published_version_id FROM aronia.parts WHERE entry_id = $2 AND locale = $3)",
            list.ToJsonString(), Guid.Parse(entry), locale);

    private static Task<Reply> RestoreAsync(AroniaTestHost host, string entry, string version, string? changeset = null)
    {
        var body = new JsonObject { ["entry"] = entry, ["version"] = version };
        if (changeset is null)
        {
            body["target"] = "shared";
        }
        else
        {
            body["changeset"] = changeset;
        }
        return host.Authoring.PostJson($"entries/{entry}/versions/{version}/restore", body);
    }

    private static async Task<JsonObject> EntryAsync(AroniaTestHost host, string entry, string locale, string? changeset = null)
    {
        var url = $"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}");
        return (await host.Authoring.GetJson(url)).Expect(HttpStatusCode.OK).Json;
    }

    private static Task<Reply> AlignAsync(AroniaTestHost host, string entry, string field, string from, string? changeset = null, long? baseRevision = null,
        bool dryRun = false, HttpClient? client = null)
    {
        var body = new JsonObject { ["field"] = field, ["from"] = from };
        if (changeset is null) body["target"] = "shared";
        else body["changeset"] = changeset;
        if (baseRevision is not null) body["baseRevision"] = baseRevision;
        var url = $"entries/{entry}/align-list" + (dryRun ? "?dryRun=true" : "");
        return (client ?? host.Authoring).PostJson(url, body);
    }

    private static async Task<bool> CheckpointHoldsAsync(AroniaTestHost host, string entry, string locale, string text)
    {
        var versions = (await host.Authoring.GetJson($"entries/{entry}/versions?locale={locale}&kind=checkpoint&limit=100"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        foreach (var version in versions)
        {
            var read = (await host.Authoring.GetJson($"entries/{entry}/versions/{version!["id"]}")).Expect(HttpStatusCode.OK).Json;
            if (read.ToJsonString().Contains(text, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static List<JsonObject> Warnings(JsonNode result, string code) =>
        [.. result["warnings"]!.AsArray().OfType<JsonObject>().Where(w => (string?)w["code"] == code)];

    [Fact]
    public async Task Align_from_en_takes_en_items_and_order_first_and_puts_items_only_nb_has_after_them()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("b", "B nb"), Input("c", "C nb")]);
        var before = (await EntryAsync(host, id, "en"))["sys"]!["revision"]!;

        var result = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b", "c"], Keys(en));
        Assert.Equal(["a", "b", "c"], Keys(nb));
        Assert.Equal("A en", Label(en, "a"));
        Assert.Equal("B en", Label(en, "b"));
        Assert.Null(Label(en, "c"));
        Assert.Equal("inv-c", Name(en, "c"));
        Assert.Null(Label(nb, "a"));
        Assert.Equal("inv-a", Name(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
        Assert.Equal("C nb", Label(nb, "c"));

        // One revision for every part, each part with its own entry.draftSaved, and the result names nb.
        var revision = (long)result["entry"]!["sys"]!["revision"]!;
        Assert.NotEqual((long)before!, revision);
        var other = Assert.Single(result["otherLocales"]!.AsArray())!;
        Assert.Equal("nb", (string?)other["locale"]);
        Assert.Equal(revision, (long)other["revision"]!);
        Assert.Equal(revision, (long)en["sys"]!["revision"]!);
        Assert.Equal(revision, (long)nb["sys"]!["revision"]!);
        Assert.Equal(2, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND CAST(payload ->> 'revision' AS BIGINT) = $2 AND payload ->> 'locale' IN ('en', 'nb')",
            Guid.Parse(id), revision));
        // The changes are the from language's: item c was added at the end.
        Assert.Contains(result["changes"]!.AsArray(), c => (string?)c!["path"] == "inputs[k:c]" && c["before"] is null && c["after"] is not null);
    }

    [Fact]
    public async Task Align_from_nb_takes_nb_items_and_order_first()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("b", "B nb"), Input("c", "C nb")]);

        var result = (await AlignAsync(host, id, "inputs", "nb")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["b", "c", "a"], Keys(en));
        Assert.Equal(["b", "c", "a"], Keys(nb));
        Assert.Equal("B en", Label(en, "b"));
        Assert.Equal("A en", Label(en, "a"));
        Assert.Null(Label(en, "c"));
        Assert.Null(Label(nb, "a"));
        Assert.Equal("inv-a", Name(nb, "a"));
        Assert.Equal("B nb", Label(nb, "b"));
        Assert.Equal("C nb", Label(nb, "c"));
        Assert.Equal("nb", (string?)result["entry"]!["locale"]);
        Assert.Equal("en", (string?)Assert.Single(result["otherLocales"]!.AsArray())!["locale"]);
        Assert.Contains(result["changes"]!.AsArray(), c => (string?)c!["path"] == "inputs[k:a]" && c["before"] is null && c["after"] is not null);
    }

    [Fact]
    public async Task Align_when_no_language_shares_a_key_puts_the_others_after_from_with_empty_texts()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-a-en"), Input("b", "B en", "inv-b-en")],
            [Input("c", "C nb", "inv-c-nb"), Input("d", "D nb", "inv-d-nb")]);

        var result = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b", "c", "d"], Keys(en));
        Assert.Equal(["a", "b", "c", "d"], Keys(nb));
        Assert.Equal("A en", Label(en, "a"));
        Assert.Equal("B en", Label(en, "b"));
        Assert.Null(Label(en, "c"));
        Assert.Null(Label(en, "d"));
        Assert.Null(Label(nb, "a"));
        Assert.Null(Label(nb, "b"));
        Assert.Equal("C nb", Label(nb, "c"));
        Assert.Equal("D nb", Label(nb, "d"));
        // Invariant values follow from, or the first language holding an item only others have.
        Assert.Equal("inv-a-en", Name(nb, "a"));
        Assert.Equal("inv-b-en", Name(nb, "b"));
        Assert.Equal("inv-c-nb", Name(en, "c"));
        Assert.Equal("inv-d-nb", Name(en, "d"));
        Assert.DoesNotContain("textsLost", result.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("nb", (string?)Assert.Single(result["otherLocales"]!.AsArray())!["locale"]);
    }

    [Fact]
    public async Task Align_with_no_difference_is_unchanged_and_writes_nothing()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var events = await Database.CountEventsAsync(host, "entry.draftSaved");
        var revision = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;

        var result = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;

        Assert.True((bool)result["unchanged"]!, result.ToJsonString());
        Assert.Null(result["undo"]);
        Assert.Empty(result["otherLocales"]!.AsArray());
        Assert.Equal(events, await Database.CountEventsAsync(host, "entry.draftSaved"));
        Assert.Equal(revision, (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!);
    }

    [Fact]
    public async Task Align_keeps_both_languages_texts_and_takes_invariant_values_from_from_with_warning_and_checkpoint()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-en")],
            [Input("a", "A nb", "inv-nb")]);

        var result = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal("A en", Label(en, "a"));
        Assert.Equal("A nb", Label(nb, "a"));
        Assert.Equal("inv-en", Name(en, "a"));
        Assert.Equal("inv-en", Name(nb, "a"));
        var warning = Assert.Single(Warnings(result, "textsLost"));
        Assert.Equal("nb", Assert.Single(JsonAssert.Strings(warning["locales"])));
        Assert.Contains("invariant", (string?)warning["message"], StringComparison.Ordinal);
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "inv-nb"), "the replaced invariant value is in nb's checkpoint");
        Assert.False(await CheckpointHoldsAsync(host, id, "en", "inv-en"), "en had no removed text to checkpoint");
    }

    [Fact]
    public async Task Align_replaces_an_item_of_another_shape_and_checkpoints_its_texts_with_a_warning()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-en")],
            [Note("a", "Note nb")]);

        var result = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;

        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a"], Keys(nb));
        Assert.Equal("formInput", (string?)Item(nb, "a")["type"]);
        Assert.Null(Label(nb, "a"));
        Assert.Equal("inv-en", Name(nb, "a"));
        var warning = Assert.Single(Warnings(result, "textsLost"));
        Assert.Equal("nb", Assert.Single(JsonAssert.Strings(warning["locales"])));
        Assert.Contains("texts", (string?)warning["message"], StringComparison.Ordinal);
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "Note nb"));
    }

    [Fact]
    public async Task Align_dry_run_writes_nothing_and_matches_the_real_result()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("c", "C nb")]);
        var events = await Database.CountEventsAsync(host, "entry.draftSaved");

        var dry = (await AlignAsync(host, id, "inputs", "en", dryRun: true)).Expect(HttpStatusCode.OK).Json;

        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(events, await Database.CountEventsAsync(host, "entry.draftSaved"));
        Assert.True((bool)dry["dryRun"]!);
        Assert.Equal("nb", (string?)Assert.Single(dry["otherLocales"]!.AsArray())!["locale"]);
        var real = (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal((bool)real["unchanged"]!, (bool)dry["unchanged"]!);
        Assert.Equal(real["changes"]!.ToJsonString(), dry["changes"]!.ToJsonString());
    }

    [Fact]
    public async Task Align_refuses_unknown_fields_non_component_fields_non_localized_fields_and_a_missing_from_variant()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [Input("a", "A en")], [Input("a", "A nb")]);

        (await AlignAsync(host, id, "missing", "en")).Problem(HttpStatusCode.BadRequest, "usage", "unknownField");
        var notComponents = (await AlignAsync(host, id, "title", "en")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Contains("'title' is not a component list", (string?)notComponents["detail"], StringComparison.Ordinal);
        Assert.Contains("localized Components field", (string?)notComponents["hint"], StringComparison.Ordinal);
        var note = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "note", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject { ["heading"] = "Note" },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var notLocalized = (await AlignAsync(host, note, "sections", "en")).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Contains("'sections' is not localized", (string?)notLocalized["detail"], StringComparison.Ordinal);
        Assert.Contains("localized Components field", (string?)notLocalized["hint"], StringComparison.Ordinal);
        var missingFrom = (await AlignAsync(host, id, "inputs", "de")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Contains("de", (string?)missingFrom["detail"], StringComparison.Ordinal);

        // A site locale the entry has no variant in, in the shared drafts or in a changeset.
        var noNb = await CreateFormAsync(host, Input("a", "A en"));
        (await AlignAsync(host, noNb, "inputs", "nb")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Later" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        (await AlignAsync(host, id, "inputs", "nb", changeset)).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task Align_refuses_a_limited_grant_that_leaves_out_a_changed_language()
    {
        const string Limited = "limited@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Limited}:Locales:0"] = "en",
            });
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("c", "C nb")]);
        using var limited = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Limited, "Limited", ["content:read", "content:write"], Ct));

        var dry = (await AlignAsync(host, id, "inputs", "en", dryRun: true, client: limited))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains("'nb'", (string?)dry["detail"], StringComparison.Ordinal);
        Assert.Contains("matched list", (string?)dry["detail"], StringComparison.Ordinal);
        var real = (await AlignAsync(host, id, "inputs", "en", client: limited))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Equal((string?)dry["detail"], (string?)real["detail"]);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(0, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.events WHERE entry_id = $1 AND type = 'entry.draftSaved' AND actor ->> 'id' = $2", Guid.Parse(id), Limited));
    }

    [Fact]
    public async Task Align_warns_for_a_claim_on_the_list_field_and_not_one_on_another_field()
    {
        const string Kari = "kari@example.com";
        const string Ola = "ola@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
                ["Aronia:Leases:Blocking"] = "false",
            });
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("c", "C nb")]);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, Kari, ["content:read", "content:write"], Ct));
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, Ola, ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["field"] = "title", ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["field"] = "inputs", ["target"] = "shared" })).Expect(HttpStatusCode.OK);

        var result = (await AlignAsync(host, id, "inputs", "en", client: ola)).Expect(HttpStatusCode.OK).Json;

        var warning = Assert.Single(Warnings(result, "leasedBy"));
        Assert.Contains("'inputs'", (string?)warning["message"], StringComparison.Ordinal);
        Assert.Contains("'nb'", (string?)warning["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_blocking_leases_a_claim_on_the_list_field_refuses_align_and_writes_nothing()
    {
        const string Kari = "kari@example.com";
        const string Ola = "ola@example.com";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(
            cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
                ["Aronia:Leases:Blocking"] = "true",
            });
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("c", "C nb")]);
        using var kari = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Kari, Kari, ["content:read", "content:write"], Ct));
        using var ola = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(Ola, Ola, ["content:read", "content:write"], Ct));
        (await kari.PostJson($"entries/{id}/leases", new JsonObject { ["locale"] = "nb", ["field"] = "inputs", ["target"] = "shared" })).Expect(HttpStatusCode.OK);

        (await AlignAsync(host, id, "inputs", "en", client: ola)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "c"], Keys(await EntryAsync(host, id, "nb")));
    }

    [Fact]
    public async Task Align_in_a_changeset_writes_only_its_drafts_and_leaves_published_and_shared_as_they_were()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Align" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        // nb gets a changeset draft (with inputs changed), then its draft is made to differ.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset, ["set"] = new JsonObject { ["inputs[k:b].label"] = "B nb, changed" },
        })).Expect(HttpStatusCode.OK);
        await SetDraftListAsync(host, id, "nb", Items(Input("a", "A nb, changed"), Input("b", "B nb, changed"), Input("c", "C nb")), changeset);

        var result = (await AlignAsync(host, id, "inputs", "en", changeset)).Expect(HttpStatusCode.OK).Json;

        // In the changeset both languages have the union; published and shared drafts are untouched.
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en", changeset)));
        var nbInChangeset = await EntryAsync(host, id, "nb", changeset);
        Assert.Equal(["a", "b", "c"], Keys(nbInChangeset));
        Assert.Equal("A nb, changed", Label(nbInChangeset, "a"));
        Assert.Equal("B nb, changed", Label(nbInChangeset, "b"));
        Assert.Equal("C nb", Label(nbInChangeset, "c"));
        Assert.Equal("C nb", Label(nbInChangeset, "c"));
        Assert.Null(Label(await EntryAsync(host, id, "en", changeset), "c"));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb")));
        Assert.Equal(changeset, (string?)result["target"]!["changeset"]!["id"]);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND changeset_id = $2 AND locale = 'en'", Guid.Parse(id), Guid.Parse(changeset)));
    }

    [Fact]
    public async Task Align_refuses_a_base_revision_of_another_layer_or_a_changed_list()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var oldRevision = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        await SetDraftListAsync(host, id, "nb", Items(Input("a", "A nb"), Input("b", "B nb"), Input("c", "C nb")));

        // baseRevision is the revision of the view the caller read: en's read allows aligning the differing nb.
        (await AlignAsync(host, id, "inputs", "en", baseRevision: oldRevision)).Expect(HttpStatusCode.OK);

        // A base revision newer than the view is a revision mismatch.
        var tooNew = oldRevision + 1000;
        var newer = (await AlignAsync(host, id, "inputs", "en", baseRevision: tooNew))
            .Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("newer than", (string?)newer["detail"], StringComparison.Ordinal);

        // A revision from another layer is refused when the write changes something.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:c].label"] = "C en" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en")));
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "nb")));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Other view" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        // Drafts in en and nb that change another field bump the changeset view's revision without changing its inputs.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["summary"] = "Also in a changeset" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset, ["set"] = new JsonObject { ["summary"] = "In a changeset" },
        })).Expect(HttpStatusCode.OK);
        await SetDraftListAsync(host, id, "nb", Items(Input("a", "A nb"), Input("b", "B nb")), changeset);
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en", changeset)));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "nb", changeset)));
        var sharedRevision = (long)(await EntryAsync(host, id, "en"))["sys"]!["revision"]!;
        var otherLayer = (await AlignAsync(host, id, "inputs", "en", changeset, baseRevision: sharedRevision))
            .Problem(HttpStatusCode.Conflict, "conflict", "revisionMismatch");
        Assert.Contains("another view", (string?)otherLayer["detail"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Align_works_on_a_localized_component_list_without_matched()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-en"), Input("b", "B en", "inv-b-en")],
            [Input("b", "B nb", "inv-b-nb"), Input("c", "C nb", "inv-c-nb")], field: "ordinary");

        var result = (await AlignAsync(host, id, "ordinary", "en")).Expect(HttpStatusCode.OK).Json;

        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b", "c"], Keys(en, "ordinary"));
        Assert.Equal(["a", "b", "c"], Keys(nb, "ordinary"));
        Assert.Equal("A en", Label(en, "a", "ordinary"));
        Assert.Null(Label(en, "c", "ordinary"));
        Assert.Equal("inv-en", Name(en, "a", "ordinary"));
        Assert.Equal("inv-c-nb", Name(en, "c", "ordinary"));
        Assert.Null(Label(nb, "a", "ordinary"));
        Assert.Equal("inv-en", Name(nb, "a", "ordinary"));
        Assert.Equal("B nb", Label(nb, "b", "ordinary"));
        Assert.Equal("C nb", Label(nb, "c", "ordinary"));
        Assert.Contains(result["changes"]!.AsArray(), c => (string?)c!["path"] == "ordinary[k:c]" && c["before"] is null && c["after"] is not null);
        Assert.Null(result["undo"]);
        Assert.Equal(["en", "nb"], result["checkpoints"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Align_checkpoints_every_changed_language_and_restoreVersion_brings_back_what_was_there()
    {
        await using var host = await Hosts.StartAsync();
        // The first review example: en [a,b], nb [b,c], aligned from en, on a field without [Matched].
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("b", "B nb"), Input("c", "C nb")], field: "ordinary");

        var result = (await AlignAsync(host, id, "ordinary", "en")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(result["undo"]);
        var checkpoints = result["checkpoints"]!.AsObject();
        Assert.Equal(["en", "nb"], checkpoints.Select(p => p.Key).Order(StringComparer.Ordinal));
        var enCheckpoint = (string)checkpoints["en"]!;
        var nbCheckpoint = (string)checkpoints["nb"]!;
        Assert.True(await CheckpointHoldsAsync(host, id, "en", "A en"));
        Assert.True(await CheckpointHoldsAsync(host, id, "nb", "C nb"));
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "en"), "ordinary"));
        Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "nb"), "ordinary"));

        // entries.restoreVersion in each language brings back what was there before aligning.
        (await RestoreAsync(host, id, enCheckpoint)).Expect(HttpStatusCode.OK);
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en"), "ordinary"));
        Assert.Equal("A en", Label(await EntryAsync(host, id, "en"), "a", "ordinary"));
        (await RestoreAsync(host, id, nbCheckpoint)).Expect(HttpStatusCode.OK);
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["b", "c"], Keys(nb, "ordinary"));
        Assert.Equal("B nb", Label(nb, "b", "ordinary"));
        Assert.Equal("C nb", Label(nb, "c", "ordinary"));
        Assert.Equal(["a", "b"], Keys(await EntryAsync(host, id, "en"), "ordinary"));
    }

    [Fact]
    public async Task Align_works_when_a_language_has_an_unpublished_draft_with_conflict_markers()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("c", "C en")],
            [Input("a", "A nb"), Input("b", "B nb")], field: "ordinary");
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // A conflict marker on nb's ordinary list: its shared draft and a changeset both edit the field.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["target"] = "shared", ["set"] = new JsonObject { ["ordinary[k:a].label"] = "Shared nb" },
        })).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Published nb" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "nb", ["changeset"] = changeset, ["set"] = new JsonObject { ["ordinary[k:a].label"] = "Changeset nb" },
        })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Contains((await EntryAsync(host, id, "nb"))["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "ordinary");

        // Aligning from en merges nb's items and writes nb's draft without losing the conflict marker.
        var result = (await AlignAsync(host, id, "ordinary", "en")).Expect(HttpStatusCode.OK).Json;
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "c", "b"], Keys(en, "ordinary"));
        Assert.Equal(["a", "c", "b"], Keys(nb, "ordinary"));
        Assert.Equal("A en", Label(en, "a", "ordinary"));
        Assert.Equal("C en", Label(en, "c", "ordinary"));
        Assert.Equal("Shared nb", Label(nb, "a", "ordinary"));
        Assert.Equal("B nb", Label(nb, "b", "ordinary"));
        Assert.Null(Label(nb, "c", "ordinary"));
        Assert.Equal(["en", "nb"], result["checkpoints"]!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Contains(nb["sys"]!["conflicts"]!.AsArray(), m => (string?)m!["field"] == "ordinary");
    }

    [Fact]
    public async Task Align_checkpoints_a_replaced_invariant_value_and_restoreVersion_brings_it_back_on_a_field_without_matched()
    {
        await using var host = await Hosts.StartAsync();
        // The second review example: aligning from en replaces nb's invariant value, and adds nb's item to en.
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-en")],
            [Input("a", "A nb", "inv-nb"), Input("b", "B nb", "inv-b-nb")], field: "ordinary");

        var result = (await AlignAsync(host, id, "ordinary", "en")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(result["undo"]);
        Assert.Single(Warnings(result, "textsLost"));
        var checkpoints = result["checkpoints"]!.AsObject();
        Assert.Equal(["en", "nb"], checkpoints.Select(p => p.Key).Order(StringComparer.Ordinal));
        var enCheckpoint = (string)checkpoints["en"]!;
        var nbCheckpoint = (string)checkpoints["nb"]!;
        var en = await EntryAsync(host, id, "en");
        var nb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(en, "ordinary"));
        Assert.Equal("inv-b-nb", Name(en, "b", "ordinary"));
        Assert.Equal(["a", "b"], Keys(nb, "ordinary"));
        Assert.Equal("inv-en", Name(nb, "a", "ordinary"));

        (await RestoreAsync(host, id, nbCheckpoint)).Expect(HttpStatusCode.OK);
        var restoredNb = await EntryAsync(host, id, "nb");
        Assert.Equal(["a", "b"], Keys(restoredNb, "ordinary"));
        Assert.Equal("inv-nb", Name(restoredNb, "a", "ordinary"));
        Assert.Equal("A nb", Label(restoredNb, "a", "ordinary"));
        Assert.Equal("inv-b-nb", Name(restoredNb, "b", "ordinary"));
        (await RestoreAsync(host, id, enCheckpoint)).Expect(HttpStatusCode.OK);
        var restoredEn = await EntryAsync(host, id, "en");
        Assert.Equal(["a"], Keys(restoredEn, "ordinary"));
        Assert.Equal("inv-en", Name(restoredEn, "a", "ordinary"));
        Assert.Equal("A en", Label(restoredEn, "a", "ordinary"));
    }

    [Theory]
    [InlineData("published")]
    [InlineData("shared")]
    [InlineData("changeset")]
    public async Task Schema_plan_refuses_turning_matched_on_while_languages_differ_and_names_the_entries(string layer)
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        var other = Items(Input("a", "A nb"), Input("b", "B nb"), Input("c", "C nb"));
        string? changeset = null;
        if (layer == "published")
        {
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            await SetPublishedListAsync(host, id, "nb", other);
        }
        else if (layer == "shared")
        {
            await SetDraftListAsync(host, id, "nb", other);
        }
        else
        {
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
            changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Align" }))
                .Expect(HttpStatusCode.Created).Json["id"]!;
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
            {
                ["locale"] = "nb", ["changeset"] = changeset, ["set"] = new JsonObject { ["title"] = "Skjema endret" },
            })).Expect(HttpStatusCode.OK);
            await SetDraftListAsync(host, id, "nb", other, changeset);
            Assert.Equal(["a", "b", "c"], Keys(await EntryAsync(host, id, "nb", changeset)));
        }
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.False((bool)step["supported"]!);
        Assert.Equal(1, (int)step["affectedCount"]!);
        Assert.Equal(id, (string?)step["affected"]![0]);
        Assert.Contains("1 entry has languages whose matched lists differ", (string?)step["description"], StringComparison.Ordinal);
        Assert.Contains(id, (string?)step["description"], StringComparison.Ordinal);
        Assert.Contains("entries.alignList", (string?)step["description"], StringComparison.Ordinal);
        // Applying is refused with a hint that names entries.alignList.
        var refused = (await host.Authoring.PostJson("schema/apply", new JsonObject())).Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.Contains("entries.alignList", (string?)refused["hint"], StringComparison.Ordinal);

        // Aligning in the layer that differs lets the plan apply.
        (await AlignAsync(host, id, "inputs", "en", changeset)).Expect(HttpStatusCode.OK);
        if (layer == "published")
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
            {
                ["locale"] = "en", ["target"] = "shared", ["set"] = new JsonObject { ["inputs[k:c].label"] = "C en" },
            })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        }
        var after = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var afterStep = after["steps"]!.AsArray().Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.True((bool)afterStep["supported"]!);
    }

    [Fact]
    public async Task Schema_plan_allows_turning_matched_on_when_every_entry_has_empty_lists()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host, [], []);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.True((bool)step["supported"]!);
        Assert.DoesNotContain("refused", (string?)step["description"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_plan_refuses_turning_item_invariance_on_when_matched_languages_differ_and_allows_it_after_align()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-en")],
            [Input("a", "A nb", "inv-nb")]);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "formInput", "name").Remove("matchedInvariant"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["type"] == "formInput" && (string?)s["field"] == "name")!;
        Assert.False((bool)step["supported"]!);
        Assert.Equal(id, (string?)step["affected"]![0]);
        Assert.Contains("entries.alignList", (string?)step["description"], StringComparison.Ordinal);

        (await AlignAsync(host, id, "inputs", "en")).Expect(HttpStatusCode.OK);
        var after = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        Assert.True((bool)after["steps"]!.AsArray().Single(s => (string?)s!["type"] == "formInput" && (string?)s["field"] == "name")!["supported"]!);
    }

    [Fact]
    public async Task Schema_plan_refusal_is_bounded_to_a_count_and_the_first_five_entries()
    {
        await using var host = await Hosts.StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 22; i++)
        {
            var id = await FormWithLanguagesAsync(host,
                [Input("a", $"A en {i}")],
                [Input("a", $"A nb {i}"), Input("b", $"B nb {i}")]);
            ids.Add(id);
        }
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!;
        var step = plan["steps"]!.AsArray().Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.False((bool)step["supported"]!);
        Assert.Equal(22, (int)step["affectedCount"]!);
        var ordered = ids.Select(Guid.Parse).Order().Select(g => g.ToString()).ToList();
        Assert.Equal(ordered.Take(20), step["affected"]!.AsArray().Select(x => (string?)x)!);
        var description = (string?)step["description"];
        Assert.Contains("22 entries have languages whose matched lists differ", description, StringComparison.Ordinal);
        Assert.Contains("and 17 more", description, StringComparison.Ordinal);
        foreach (var id in ordered.Take(5))
        {
            Assert.Contains(id, description, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(ordered[5], description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Schema_plan_skips_a_language_a_changeset_unpublishes()
    {
        await using var host = await Hosts.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en"), Input("b", "B en")],
            [Input("a", "A nb"), Input("b", "B nb")]);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Align" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        // The changeset drafts a new item in en only; nb still holds the published list.
        (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["summary"] = "In the changeset" },
        })).Expect(HttpStatusCode.OK);
        await SetDraftListAsync(host, id, "en", Items(Input("a", "A en"), Input("b", "B en"), Input("c", "C en")), changeset);
        await SchemaPlanTests.PretendAppliedAsync(host, m => Field(m, "form", "inputs").Remove("matched"));

        // While nb is part of the changeset, its published list is compared and the plan is refused.
        var refused = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray()
            .Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.False((bool)refused["supported"]!);
        Assert.Equal(id, (string?)refused["affected"]![0]);

        // Unpublishing nb in the changeset takes it down there: the plan skips it and can apply.
        (await host.Authoring.PostJson($"entries/{id}/unpublish", new JsonObject
        {
            ["locales"] = new JsonArray("nb"), ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        var aligned = (await AlignAsync(host, id, "inputs", "en", changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)aligned["unchanged"]!);
        var step = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray()
            .Single(s => (string?)s!["type"] == "form" && (string?)s["field"] == "inputs")!;
        Assert.True((bool)step["supported"]!, step.ToJsonString());
    }

    [Fact]
    public async Task A_site_aligns_before_deploying_matched_and_the_new_model_starts_finding_every_text()
    {
        static void WithoutMatched(JsonObject m) => EditedModel.Field(m, "form", "inputs").Remove("matched");
        EditedModel.Use(WithoutMatched);
        await using var host = await EditedModel.StartAsync();
        var id = await FormWithLanguagesAsync(host,
            [Input("a", "A en", "inv-a-en"), Input("b", "B en", "inv-b-en")],
            [Input("b", "B nb", "inv-b-nb"), Input("a", "A nb", "inv-a-nb")]);

        // A deploy with [Matched] is refused while the entry's languages differ.
        EditedModel.Use(_ => { });
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.RestartAsync());
        Assert.Contains("Turn on [Matched] for 'form.inputs'", refused.Message, StringComparison.Ordinal);
        Assert.Contains(id, refused.Message, StringComparison.Ordinal);
        Assert.Contains("entries.alignList", refused.Message, StringComparison.Ordinal);

        // With the model as it is, align the entry the plan names and publish it.
        EditedModel.Use(WithoutMatched);
        var old = await host.RestartAsync();
        (await AlignAsync(old, id, "inputs", "en")).Expect(HttpStatusCode.OK);
        (await old.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);

        // The deploy with [Matched] starts and serves every text in both languages.
        EditedModel.Use(_ => { });
        await using var deployed = await old.RestartAsync();
        foreach (var (locale, labels) in new[]
        {
            ("en", new (string Key, string Label, string Name)[] { ("a", "A en", "inv-a-en"), ("b", "B en", "inv-b-en") }),
            ("nb", new (string Key, string Label, string Name)[] { ("a", "A nb", "inv-a-en"), ("b", "B nb", "inv-b-en") }),
        })
        {
            var fields = (await deployed.Query.GetJson($"entries/{id}?site=docs&locale={locale}")).Expect(HttpStatusCode.OK).Json["fields"]!;
            var items = fields["inputs"]!.AsArray();
            Assert.Equal(["a", "b"], items.Select(i => (string?)i!["key"]));
            foreach (var (key, label, name) in labels)
            {
                var item = items.OfType<JsonObject>().Single(i => (string?)i["key"] == key);
                Assert.Equal(label, (string?)item["fields"]!["label"]);
                Assert.Equal(name, (string?)item["fields"]!["name"]);
            }
        }
    }
}
