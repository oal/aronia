using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Matched-list removal and undo beside field claims (docs/adr/0046, issue 826): a claim on the carried field is met
/// the same way in both directions, in every language changed, and a refused write writes nothing.
/// </summary>
public sealed class MatchedListClaimUndoTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(bool blocking) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?>
            {
                [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
                [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
                ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
            });

    private static JsonObject Input(string key, string? label) => new()
    {
        ["key"] = key,
        ["type"] = "formInput",
        ["fields"] = new JsonObject { ["label"] = label, ["name"] = "inv-" + key },
    };

    private static async Task<string> FormAsync(AroniaTestHost host)
    {
        var created = (await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "form", ["locale"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Form",
                ["inputs"] = new JsonArray(Input("a", "A en"), Input("b", "B en")),
            },
        })).Expect(HttpStatusCode.Created).Json;
        var id = (string)created["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{id}/locales", new JsonObject
        {
            ["locale"] = "nb", ["from"] = "en", ["target"] = "shared",
            ["fields"] = new JsonObject
            {
                ["title"] = "Skjema",
                ["inputs"] = new JsonArray(Input("a", "A nb"), Input("b", "B nb")),
            },
        })).Expect(HttpStatusCode.Created);
        return id;
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static Task<Reply> ClaimAsync(HttpClient client, string entry, string locale, string field, string? changeset = null)
    {
        var body = new JsonObject { ["locale"] = locale, ["field"] = field };
        if (changeset is null) body["target"] = "shared"; else body["changeset"] = changeset;
        return client.PostJson($"entries/{entry}/leases", body);
    }

    private static Task<Reply> RemoveAsync(HttpClient client, string entry, string? changeset = null) =>
        client.PatchJson($"entries/{entry}", changeset is null
            ? new JsonObject
            {
                ["locale"] = "en", ["target"] = "shared",
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
            }
            : new JsonObject
            {
                ["locale"] = "en", ["changeset"] = changeset,
                ["ops"] = new JsonArray(new JsonObject { ["op"] = "remove", ["path"] = "inputs", ["key"] = "b" }),
            });

    private static async Task<List<string?>> KeysAsync(AroniaTestHost host, string entry, string locale, string? changeset = null) =>
        [.. (await host.Authoring.GetJson($"entries/{entry}?locale={locale}" + (changeset is null ? "" : $"&changeset={changeset}")))
            .Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray().Select(i => (string?)i!["key"])];

    private static List<string> LeasedBy(JsonNode result) =>
        [.. result["warnings"]!.AsArray().Where(w => (string?)w!["code"] == "leasedBy").Select(w => (string)w!["message"]!)];

    [Fact]
    public async Task Removal_and_undo_warn_for_a_claim_on_the_carried_field_in_both_directions()
    {
        await using var host = await StartAsync(blocking: false);
        var id = await FormAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await ClaimAsync(kari, id, "nb", "inputs")).Expect(HttpStatusCode.OK);

        var removed = (await RemoveAsync(ola, id)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("'inputs'", Assert.Single(LeasedBy(removed)));
        Assert.Equal(["a"], await KeysAsync(host, id, "en"));
        Assert.Equal(["a"], await KeysAsync(host, id, "nb"));

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var undone = (await ola.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("'inputs'", Assert.Single(LeasedBy(undone)));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "en"));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "nb"));
        var nb = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray()
            .Single(i => (string?)i!["key"] == "b")!;
        Assert.Equal("B nb", (string?)nb["fields"]!["label"]);
    }

    [Fact]
    public async Task Undo_with_restoreTexts_warns_for_claims_in_every_language_it_changes()
    {
        await using var host = await StartAsync(blocking: false);
        var id = await FormAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var removed = (await RemoveAsync(ola, id)).Expect(HttpStatusCode.OK).Json;
        (await ClaimAsync(kari, id, "en", "inputs")).Expect(HttpStatusCode.OK);
        (await ClaimAsync(kari, id, "nb", "inputs")).Expect(HttpStatusCode.OK);
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var undone = (await ola.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        var warnings = LeasedBy(undone);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, w => w.Contains("'en'", StringComparison.Ordinal) && w.Contains("'inputs'", StringComparison.Ordinal));
        Assert.Contains(warnings, w => w.Contains("'nb'", StringComparison.Ordinal) && w.Contains("'inputs'", StringComparison.Ordinal));
        var nb = (await host.Authoring.GetJson($"entries/{id}?locale=nb")).Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray()
            .Single(i => (string?)i!["key"] == "b")!;
        Assert.Equal("B nb", (string?)nb["fields"]!["label"]);
    }

    [Fact]
    public async Task With_blocking_leases_a_claim_refuses_the_removal_and_nothing_is_written()
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await ClaimAsync(kari, id, "nb", "inputs")).Expect(HttpStatusCode.OK);

        (await RemoveAsync(ola, id)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "en"));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "nb"));
    }

    [Fact]
    public async Task With_blocking_leases_a_claim_on_the_undone_field_refuses_the_undo_and_nothing_is_written()
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var removed = (await RemoveAsync(ola, id)).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(["a"], await KeysAsync(host, id, "en"));
        Assert.Equal(["a"], await KeysAsync(host, id, "nb"));
        (await ClaimAsync(kari, id, "nb", "inputs")).Expect(HttpStatusCode.OK);

        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        (await ola.PatchJson($"entries/{id}", undo)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal(["a"], await KeysAsync(host, id, "en"));
        Assert.Equal(["a"], await KeysAsync(host, id, "nb"));
    }

    [Fact]
    public async Task Undo_checks_claims_on_the_fields_it_changes_not_other_fields()
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var removed = (await RemoveAsync(ola, id)).Expect(HttpStatusCode.OK).Json;
        // Kari claimed 'title', which the undo does not change.
        (await ClaimAsync(kari, id, "nb", "title")).Expect(HttpStatusCode.OK);
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var undone = (await ola.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(LeasedBy(undone));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "nb"));
    }

    [Fact]
    public async Task Undo_in_a_changeset_checks_claims_on_the_field_it_changes_not_another()
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.GetJson($"entries/{id}/versions?locale=nb&kind=published&limit=1"))
            .Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var nbVersion = (string)published[0]!["id"]!;
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Claims" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        // Kari claimed 'title' in nb, which this write does not change.
        (await ClaimAsync(kari, id, "nb", "title", changeset)).Expect(HttpStatusCode.OK);

        var written = (await ola.PatchJson($"entries/{id}", new JsonObject
        {
            ["locale"] = "en", ["changeset"] = changeset,
            ["ops"] = new JsonArray(new JsonObject
            {
                ["op"] = "insert", ["path"] = "inputs", ["value"] = Input("c", "C en"),
            }),
            ["restoreTexts"] = new JsonObject { ["nb"] = nbVersion },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(LeasedBy(written));
        Assert.Equal(["a", "b", "c"], await KeysAsync(host, id, "nb", changeset));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removal_and_undo_warn_for_a_claim_in_a_changeset_too(bool changeset)
    {
        await using var host = await StartAsync(blocking: false);
        var id = await FormAsync(host);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        string? layer = null;
        if (changeset)
        {
            layer = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Claims" }))
                .Expect(HttpStatusCode.Created).Json["id"]!;
        }
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await ClaimAsync(kari, id, "nb", "inputs", layer)).Expect(HttpStatusCode.OK);

        var removed = (await RemoveAsync(ola, id, layer)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("'inputs'", Assert.Single(LeasedBy(removed)));
        Assert.Equal(["a"], await KeysAsync(host, id, "en", layer));
        Assert.Equal(["a"], await KeysAsync(host, id, "nb", layer));
        var undo = removed["undo"]!["input"]!.DeepClone().AsObject();
        undo.Remove("entry");
        var undone = (await ola.PatchJson($"entries/{id}", undo)).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("'inputs'", Assert.Single(LeasedBy(undone)));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "en", layer));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "nb", layer));
        Assert.Equal("B nb", (string?)(await host.Authoring.GetJson($"entries/{id}?locale=nb" + (layer is null ? "" : $"&changeset={layer}")))
            .Expect(HttpStatusCode.OK).Json["fields"]!["inputs"]!.AsArray().Single(i => (string?)i!["key"] == "b")!["fields"]!["label"]);
    }

    [Fact]
    public async Task With_blocking_leases_a_claim_in_a_changeset_refuses_the_removal_and_writes_nothing()
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Claims" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await ClaimAsync(kari, id, "nb", "inputs", changeset)).Expect(HttpStatusCode.OK);

        (await RemoveAsync(ola, id, changeset)).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "en", changeset));
        Assert.Equal(["a", "b"], await KeysAsync(host, id, "nb", changeset));
        Assert.DoesNotContain((await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
            .OfType<JsonObject>(), d => (string?)d["changeset"]?["id"] == changeset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_language_that_comes_along_from_its_shared_draft_meets_claims_on_every_field_it_brings(bool blocking)
    {
        await using var host = await StartAsync(blocking);
        var id = await FormAsync(host);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Comes along" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        // The removal changes 'inputs', but Norwegian enters with the title of its shared draft too.
        (await ClaimAsync(kari, id, "nb", "title", changeset)).Expect(HttpStatusCode.OK);

        var removed = await RemoveAsync(ola, id, changeset);

        if (blocking)
        {
            removed.Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
            Assert.DoesNotContain((await host.Authoring.GetJson($"entries/{id}/drafts")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray()
                .OfType<JsonObject>(), d => (string?)d["changeset"]?["id"] == changeset);
            return;
        }
        var warning = Assert.Single(LeasedBy(removed.Expect(HttpStatusCode.OK).Json));
        Assert.Contains("'title'", warning);
        Assert.Contains("'nb'", warning);
    }

    [Theory]
    [InlineData("title", false)]
    [InlineData("inputs", true)]
    public async Task Extracting_in_a_changeset_meets_only_claims_on_the_list(string field, bool refused)
    {
        await using var host = await StartAsync(blocking: true);
        var id = await FormAsync(host);
        foreach (var locale in new[] { "en", "nb" })
        {
            (await host.Authoring.PatchJson($"entries/{id}", new JsonObject
            {
                ["locale"] = locale, ["target"] = "shared",
                ["set"] = new JsonObject
                {
                    ["inputs[k:a].shared"] = new JsonObject { ["key"] = "s1", ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Hero " + locale } },
                },
            })).Expect(HttpStatusCode.OK);
        }
        (await host.Authoring.PostJson($"entries/{id}/publish")).Expect(HttpStatusCode.OK);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Extract" }))
            .Expect(HttpStatusCode.Created).Json["id"]!;
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await ClaimAsync(kari, id, "nb", field, changeset)).Expect(HttpStatusCode.OK);

        var extracted = await ola.PostJson($"entries/{id}/components/s1/extract", new JsonObject { ["locale"] = "en", ["changeset"] = changeset });

        if (refused)
        {
            extracted.Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        }
        else
        {
            Assert.Empty(LeasedBy(extracted.Expect(HttpStatusCode.OK).Json["entry"]!));
        }
    }
}
