using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Edit leases (M11-D, docs/spec/13-admin.md#edit-leases): drafts.lease and drafts.releaseLease, the holder shared by a
/// person's sessions, takeovers and what the previous holder's renewal hears, lapsing, leases on entries.get,
/// entries.find and sites.tree, leasedBy warnings on every write to a leased part (and draftLeased with blocking
/// leases), and their cleanup.
/// </summary>
public sealed class LeaseTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(bool blocking = false) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static Task<Reply> LeaseAsync(HttpClient client, string entry, string? locale = "en", string? changeset = null, bool takeOver = false, string? field = null)
    {
        var body = new JsonObject { ["locale"] = locale };
        if (changeset is not null)
        {
            body["changeset"] = changeset;
        }
        if (takeOver)
        {
            body["takeOver"] = true;
        }
        if (field is not null)
        {
            body["field"] = field;
        }
        return client.PostJson($"entries/{entry}/leases", body);
    }

    private static List<string> Warnings(JsonNode result, string code = "leasedBy") =>
        [.. result["warnings"]!.AsArray().Where(w => (string?)w!["code"] == code).Select(w => (string)w!["message"]!)];

    private static async Task<string> ArticleAsync(AroniaTestHost host, bool withNb = true)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        var article = await Entries.CreateAndPublishAsync(host, Entries.Article("leased", "Leased", author, parent: root));
        if (withNb)
        {
            (await host.Authoring.PostJson($"entries/{article}/locales",
                new JsonObject { ["locale"] = "nb", ["fields"] = new JsonObject { ["slug"] = "leid", ["heading"] = "Leid" } })).Expect(HttpStatusCode.Created);
        }
        return article;
    }

    [Fact]
    public async Task A_lease_is_taken_renewed_shared_by_the_persons_sessions_named_to_others_taken_over_and_released()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var kariElsewhere = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);

        var taken = (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)taken["held"]!);
        Assert.False((bool)taken["takenOver"]!);
        Assert.Equal(30, (int)taken["renewAfter"]!);
        Assert.Equal("en", (string?)taken["locale"]);
        Assert.Null(taken["changeset"]);
        Assert.Equal(Kari, (string?)taken["lease"]!["actor"]!["id"]);
        var since = (string)taken["lease"]!["since"]!;
        Assert.Equal(host.Clock.GetUtcNow().AddMinutes(2), DateTimeOffset.Parse((string)taken["lease"]!["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));

        // Renewing (from another session of the same person) keeps since and moves expiresAt.
        host.Clock.Advance(TimeSpan.FromSeconds(30));
        var renewed = (await LeaseAsync(kariElsewhere, article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)renewed["held"]!);
        Assert.Equal(since, (string?)renewed["lease"]!["since"]);
        Assert.Equal(host.Clock.GetUtcNow().AddMinutes(2), DateTimeOffset.Parse((string)renewed["lease"]!["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));

        // Someone else is told who holds it (not an error); another variant is a lease of its own.
        var refused = (await LeaseAsync(ola, article)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)refused["held"]!);
        Assert.False((bool)refused["takenOver"]!);
        Assert.Equal(Kari, (string?)refused["lease"]!["actor"]!["id"]);
        Assert.Equal(Kari, (string?)refused["lease"]!["name"]);
        Assert.True((bool)(await LeaseAsync(ola, article, "nb")).Expect(HttpStatusCode.OK).Json["held"]!);
        Assert.Equal(0, await Database.CountEventsAsync(host, "draft.leaseTakenOver"));

        // Taking over is recorded, and Kari's next renewal hears who has it now.
        var over = (await LeaseAsync(ola, article, takeOver: true)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)over["held"]!);
        Assert.Equal(Ola, (string?)over["lease"]!["actor"]!["id"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "draft.leaseTakenOver"));
        var payload = JsonNode.Parse((await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE type = 'draft.leaseTakenOver'"))!)!;
        Assert.Equal(Kari, (string?)payload["from"]!["id"]);
        Assert.Equal("en", (string?)payload["locale"]);
        var lost = (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)lost["held"]!);
        Assert.True((bool)lost["takenOver"]!);
        Assert.Equal(Ola, (string?)lost["lease"]!["actor"]!["id"]);
        // The takeover shows in the entry's events to anyone who reads content.
        var events = (await kari.GetJson($"entries/{article}/events?limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(events, e => (string?)e!["type"] == "draft.leaseTakenOver");

        // Releasing someone else's lease leaves it; the holder's release removes it, and Kari takes it again.
        Assert.False((bool)(await kari.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json["released"]!);
        Assert.True((bool)(await ola.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json["released"]!);
        var again = (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)again["held"]!);
        Assert.NotEqual(since, (string?)again["lease"]!["since"]);

        // A lease lapses two minutes after its last renewal: then anyone takes it, without a takeover.
        host.Clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        var lapsed = (await LeaseAsync(ola, article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)lapsed["held"]!);
        Assert.Equal(1, await Database.CountEventsAsync(host, "draft.leaseTakenOver"));

        // A changeset's drafts are another layer; a closed changeset takes none; a version ref is refused.
        var changeset = await Cs.CreateAsync(host, "Leases");
        var inChangeset = (await LeaseAsync(kari, article, changeset: changeset)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)inChangeset["held"]!);
        Assert.Equal(changeset, (string?)inChangeset["changeset"]);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
        (await LeaseAsync(kari, article, changeset: changeset)).Problem(HttpStatusCode.Conflict, "conflict", "changesetNotOpen");
        (await LeaseAsync(kari, article, locale: "fr")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
    }

    [Fact]
    public async Task A_lease_names_its_layer_as_writes_do_a_changeset_target_needs_its_id_and_shared_takes_none()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host, withNb: false);
        using var kari = await ClientAsync(host, Kari);
        var changeset = await Cs.CreateAsync(host, "Targets");
        foreach (var path in new[] { $"entries/{article}/leases", $"entries/{article}/leases/release" })
        {
            var missing = (await kari.PostJson(path, new JsonObject { ["locale"] = "en", ["target"] = "changeset" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Equal("/changeset", (string?)missing["errors"]![0]!["pointer"]);
            var both = (await kari.PostJson(path, new JsonObject { ["locale"] = "en", ["target"] = "shared", ["changeset"] = changeset })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
            Assert.Contains("not both", (string)both["detail"]!, StringComparison.Ordinal);
        }
        // Nothing was taken by the refused calls; the pairings writes take are accepted.
        Assert.Equal(0L, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_leases"));
        var named = (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["target"] = "changeset", ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(changeset, (string?)named["changeset"]);
        var shared = (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null(shared["changeset"]);
        Assert.True((bool)(await kari.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en", ["target"] = "changeset", ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json["released"]!);
    }

    [Fact]
    public async Task Leases_show_on_entries_get_find_rows_and_tree_pages_live_ones_only()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        var (_, pages) = await Cs.PagesAsync(host, "about");
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK);
        (await LeaseAsync(ola, article, "nb")).Expect(HttpStatusCode.OK);
        // A type without variants: one lease, locale null, whatever locale is named.
        var page = (await LeaseAsync(kari, pages[0], locale: null)).Expect(HttpStatusCode.OK).Json;
        Assert.Null(page["locale"]);

        var read = (await host.Authoring.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json;
        var leases = read["sys"]!["leases"]!.AsArray();
        Assert.Equal(["en", "nb"], leases.Select(l => (string)l!["locale"]!).Order().ToList());
        var en = leases.Single(l => (string?)l!["locale"] == "en")!;
        Assert.Equal(Kari, (string?)en["actor"]!["id"]);
        Assert.Equal(Kari, (string?)en["name"]);
        Assert.Null(en["layer"]);
        Assert.NotNull(en["since"]);
        Assert.NotNull(en["expiresAt"]);
        // Write results don't carry them.
        var written = (await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Changed" }, "nb")).Expect(HttpStatusCode.OK).Json;
        Assert.False(written["entry"]!["sys"]!.AsObject().ContainsKey("leases"));

        var found = (await host.Authoring.GetJson($"entries?type=article")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(2, found.Single(i => (string?)i!["id"] == article)!["leases"]!.AsArray().Count);
        var tree = (await host.Authoring.GetJson("sites/main/tree?limit=200")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var node = tree.Single(i => (string?)i!["id"] == pages[0])!;
        Assert.Equal(Kari, (string?)node["leases"]![0]!["actor"]!["id"]);
        Assert.Null(node["leases"]![0]!["locale"]);
        Assert.Empty(tree.First(i => (string?)i!["id"] != pages[0])!["leases"]!.AsArray());

        // Lapsed leases aren't shown, and retention.expired removes their rows.
        host.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Empty((await host.Authoring.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK).Json["sys"]!["leases"]!.AsArray());
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_leases"));
        (await host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.draft_leases"));
    }

    [Fact]
    public async Task A_write_to_a_part_someone_else_leases_warns_on_every_kind_of_write_and_not_the_holder()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK);

        // The holder writes without a warning.
        var own = (await kari.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Kari's" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Warnings(own));

        // Another person: the en variant and the invariant part warn; the nb variant doesn't.
        var variant = (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Ola's" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(Warnings(variant));
        Assert.StartsWith($"{Kari} is editing this entry ('en')", warning);
        var nb = (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Olas" }, ["locale"] = "nb" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Warnings(nb));
        var invariant = (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["publishedOn"] = "2027-04-02" }, ["locale"] = "nb" })).Expect(HttpStatusCode.OK).Json;
        Assert.Single(Warnings(invariant));

        // A dry run warns as the real call does; the local developer (another actor) is warned too.
        var dry = (await ola.PatchJson($"entries/{article}?dryRun=true", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Dry" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.Contains("the change would be written", Assert.Single(Warnings(dry)), StringComparison.Ordinal);
        Assert.Contains("the change was written", warning, StringComparison.Ordinal);
        Assert.Single(Warnings((await Cs.PatchAsync(host, article, null, new JsonObject { ["heading"] = "Dev" }, "en")).Expect(HttpStatusCode.OK).Json));

        // An agent acting for Kari is a holder of its own: Kari's open form warns it.
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var agentToken = await host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(
            new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["content:read", "content:write"] },
            new ExecutionOptions(Actor.ForUser(Kari, access, ["content:read", "content:write"])), Ct);
        using var agent = host.CreateAuthoringClient(agentToken.Secret);
        var byAgent = (await agent.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Claude's" }, ["locale"] = "en", ["target"] = "shared" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Single(Warnings(byAgent));
        // Into its own changeset (another layer) nothing is leased.
        Assert.Empty(Warnings((await agent.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Claude's" }, ["locale"] = "en" }))
            .Expect(HttpStatusCode.OK).Json));

        // Restoring a version and moving the shared draft into a changeset all warn.
        var versions = (await ola.GetJson($"entries/{article}/versions?locale=en&kind=published")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        var restored = (await ola.PostJson($"entries/{article}/versions/{versions[0]!["id"]}/restore", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(Warnings(restored));
        var changeset = await Cs.CreateAsync(host, "Review");
        var moved = (await ola.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = article, ["move"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(Warnings(moved));
        // The changeset's layer: Kari's lease there warns Ola's write there and his discard.
        (await LeaseAsync(kari, article, changeset: changeset)).Expect(HttpStatusCode.OK);
        var inChangeset = (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "In review" }, ["locale"] = "en", ["changeset"] = changeset }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Contains(Warnings(inChangeset), w => w.Contains("in this changeset", StringComparison.Ordinal));
        var discarded = (await ola.PostJson($"entries/{article}/drafts/discard", new JsonObject { ["changeset"] = changeset, ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(Warnings(discarded));
        var removed = (await ola.PostJson($"changesets/{changeset}/entries/{article}/remove")).Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(Warnings(removed));
    }

    [Fact]
    public async Task With_blocking_leases_only_the_holder_writes_and_a_takeover_lets_the_other_in()
    {
        await using var host = await StartAsync(blocking: true);
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK);
        var own = (await kari.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Kari's" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Warnings(own));

        (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Ola's" }, ["locale"] = "en" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        (await ola.PostJson($"entries/{article}/drafts/discard", new JsonObject { ["target"] = "shared", ["locale"] = "en" })).Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        Assert.Equal("Kari's", (string?)(await Cs.EntryAsync(host, article, locale: "en"))["fields"]!["heading"]);
        // The other variant isn't leased.
        (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Olas" }, ["locale"] = "nb" })).Expect(HttpStatusCode.OK);

        // Taking over turns it around.
        (await LeaseAsync(ola, article, takeOver: true)).Expect(HttpStatusCode.OK);
        (await ola.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Ola's" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Kari's again" }, ["locale"] = "en" }))
            .Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        // A lapsed lease blocks nobody.
        host.Clock.Advance(TimeSpan.FromMinutes(3));
        (await kari.PatchJson($"entries/{article}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Kari's again" }, ["locale"] = "en" })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Field_claims_let_two_people_edit_different_fields_and_a_claim_meets_only_writes_to_its_field()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);

        var kariHeading = (await LeaseAsync(kari, article, field: "heading")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)kariHeading["held"]!);
        Assert.Equal("heading", (string?)kariHeading["field"]);
        Assert.Equal("heading", (string?)kariHeading["lease"]!["field"]);
        var olaSummary = (await LeaseAsync(ola, article, field: "summary")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)olaSummary["held"]!);

        // A claim on the same field meets the other's, and the answer names the holder.
        var clash = (await LeaseAsync(ola, article, field: "heading")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)clash["held"]!);
        Assert.Equal(Kari, (string?)clash["lease"]!["actor"]!["id"]);
        Assert.Equal("heading", (string?)clash["lease"]!["field"]);
        Assert.Single(clash["others"]!.AsArray());

        // Ola writes her own field with no warning; Kari's field warns.
        var summary = (await ola.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Ola's summary" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Warnings(summary));
        var heading = (await ola.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Ola's heading" } })).Expect(HttpStatusCode.OK).Json;
        Assert.StartsWith($"{Kari} is editing the field 'heading' of this entry ('en')", Assert.Single(Warnings(heading)));

        // A field every language shares is claimed once: a claim in nb meets Kari's in en.
        var kariInvariant = (await LeaseAsync(kari, article, "en", field: "publishedOn")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)kariInvariant["held"]!);
        var olaInvariant = (await LeaseAsync(ola, article, "nb", field: "publishedOn")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)olaInvariant["held"]!);
        var invariantWrite = (await ola.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "nb", ["set"] = new JsonObject { ["publishedOn"] = "2027-04-02" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Single(Warnings(invariantWrite));

        // Taking over a field tells its holder; releasing a field leaves the other claims.
        var over = (await LeaseAsync(ola, article, field: "heading", takeOver: true)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)over["held"]!);
        var lost = (await LeaseAsync(kari, article, field: "heading")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)lost["held"]!);
        Assert.True((bool)lost["takenOver"]!);
        var released = (await kari.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en", ["field"] = "publishedOn" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)released["released"]!);
        Assert.Equal("publishedOn", (string?)released["field"]);
        var notMine = (await kari.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en", ["field"] = "heading" })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)notMine["released"]!);
    }

    [Fact]
    public async Task A_whole_part_lease_meets_every_claim_and_a_takeover_replaces_all_of_them()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article, field: "heading")).Expect(HttpStatusCode.OK);
        (await LeaseAsync(kari, article, field: "summary")).Expect(HttpStatusCode.OK);

        // A claim meets a whole-part lease held by someone else.
        var whole = (await LeaseAsync(ola, article)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)whole["held"]!);
        Assert.Equal("heading", (string?)whole["field"]);
        Assert.Equal("heading", (string?)whole["lease"]!["field"]);
        Assert.Equal(2, whole["others"]!.AsArray().Count);

        // Ola takes the whole part over: every claim is replaced and Kari's next claim hears of it.
        var taken = (await LeaseAsync(ola, article, takeOver: true)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)taken["held"]!);
        Assert.Null(taken["field"]);
        Assert.Equal(1, await Database.CountEventsAsync(host, "draft.leaseTakenOver"));
        var heard = (await LeaseAsync(kari, article, field: "summary")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)heard["held"]!);
        Assert.True((bool)heard["takenOver"]!);

        // A whole part write (replacePart) meets every claim, even on a field it does not name.
        host.Clock.Advance(TimeSpan.FromMinutes(3));
        (await LeaseAsync(kari, article, field: "heading")).Expect(HttpStatusCode.OK);
        (await LeaseAsync(kari, article, field: "summary")).Expect(HttpStatusCode.OK);
        var part = (await ola.GetJson($"entries/{article}?locale=en")).Expect(HttpStatusCode.OK).Json;
        var replaced = (await ola.PutJson($"entries/{article}/parts/en",
                new JsonObject { ["fields"] = new JsonObject { ["heading"] = "Replaced" }, ["baseRevision"] = (long)part["sys"]!["revision"]! }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.NotEmpty(Warnings(replaced));
    }

    [Fact]
    public async Task Concurrent_whole_part_and_field_takes_give_one_holder()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        var answers = await Task.WhenAll(LeaseAsync(kari, article), LeaseAsync(ola, article, field: "heading"));
        Assert.Equal(1, answers.Count(a => (bool)a.Expect(HttpStatusCode.OK).Json["held"]!));
    }

    [Fact]
    public async Task A_list_move_meets_claims_on_other_fields()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article, field: "summary")).Expect(HttpStatusCode.OK);
        var inserted = (await ola.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(
                new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "One" } } },
                new JsonObject { ["op"] = "insert", ["path"] = "sections", ["value"] = new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Two" } } }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(Warnings(inserted));
        var keys = inserted["entry"]!["fields"]!["sections"]!.AsArray().Select(s => (string)s!["key"]!).ToList();
        var moved = (await ola.PatchJson($"entries/{article}", new JsonObject
        {
            ["locale"] = "en",
            ["ops"] = new JsonArray(new JsonObject { ["op"] = "move", ["path"] = "sections", ["key"] = keys[1], ["before"] = keys[0] }),
        })).Expect(HttpStatusCode.OK).Json;
        Assert.StartsWith($"{Kari} is editing", Assert.Single(Warnings(moved)));
    }

    [Fact]
    public async Task With_blocking_leases_a_field_claim_refuses_only_writes_to_that_field()
    {
        await using var host = await StartAsync(blocking: true);
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        (await LeaseAsync(kari, article, field: "heading")).Expect(HttpStatusCode.OK);
        (await ola.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Ola's" } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");
        (await ola.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Ola's" } }))
            .Expect(HttpStatusCode.OK);
    }
}
