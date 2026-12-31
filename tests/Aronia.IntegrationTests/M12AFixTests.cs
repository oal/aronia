using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Sync;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M11 verifier's findings fixed in M12-A: users.delete pseudonymizes every actor reference in event payloads (a
/// changeset's owner, a takeover's from); an agent's lease defaults to the layer its writes go to; environment sync
/// writes through blocking leases; a person isn't told their agent's lease was taken over; a lease on an entry purged
/// meanwhile is not_found, not a 500. And for the entry editor's problems panel: publishing's field problems name their
/// entry and locale.
/// </summary>
public sealed class M12AFixTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(bool blocking = false, IReadOnlyDictionary<string, string?>? extra = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            ["Aronia:Leases:Blocking"] = blocking ? "true" : "false",
        };
        foreach (var (key, value) in extra ?? new Dictionary<string, string?>())
        {
            configuration[key] = value;
        }
        return AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);
    }

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static async Task<HttpClient> AgentAsync(AroniaTestHost host, string user)
    {
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var token = await host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(
            new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["content:read", "content:write"] },
            new ExecutionOptions(Actor.ForUser(user, access, ["content:read", "content:write"])), Ct);
        return host.CreateAuthoringClient(token.Secret);
    }

    private static Task<Reply> LeaseAsync(HttpClient client, string entry, JsonObject? extra = null)
    {
        var body = new JsonObject { ["locale"] = "en" };
        foreach (var (key, value) in extra ?? [])
        {
            body[key] = value?.DeepClone();
        }
        return client.PostJson($"entries/{entry}/leases", body);
    }

    private static async Task<string> ArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        return await Entries.CreateAndPublishAsync(host, Entries.Article("leased", "Leased", author, parent: root));
    }

    [Fact]
    public async Task Deleting_a_user_pseudonymizes_every_actor_reference_in_event_payloads()
    {
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, 'Kari Nordmann', now())", Kari);
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);

        // Kari owns a changeset (its events carry owner) and holds a lease the local developer takes over (from).
        var changeset = (string)(await kari.PostJson("changesets", new JsonObject { ["title"] = "Kari's" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await kari.PostConfirmed($"changesets/{changeset}/abandon")).Expect(HttpStatusCode.OK);
        (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK);
        (await LeaseAsync(host.Authoring, article, new JsonObject { ["takeOver"] = true })).Expect(HttpStatusCode.OK);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE payload -> 'owner' ->> 'id' = $1", Kari) >= 2);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE payload -> 'from' ->> 'id' = $1", Kari));

        (await host.Authoring.PostJson($"users/{Kari}/delete")).Expect(HttpStatusCode.OK);

        // No payload names her any more, at any depth; the references name the pseudonym instead.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE strpos(payload::text, $1) > 0", Kari));
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE payload -> 'owner' ->> 'id' LIKE 'deleted-user:%'") >= 2);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'draft.leaseTakenOver' AND payload -> 'from' ->> 'id' LIKE 'deleted-user:%'"));
    }

    [Fact]
    public async Task An_agents_lease_defaults_to_the_layer_its_writes_go_to()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var agent = await AgentAsync(host, Kari);

        // Without a changeset, the agent's lease is on its per-client changeset, where its writes go.
        var lease = (await LeaseAsync(agent, article)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)lease["held"]!);
        var layer = (string?)lease["changeset"];
        Assert.NotNull(layer);
        var write = (await agent.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "Claude's" } })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(layer, (string?)write["target"]!["changeset"]!["id"]);
        Assert.Equal(layer, (string?)lease["lease"]!["layer"]);

        // target "shared" leases the shared draft, as it writes there.
        var shared = (await LeaseAsync(agent, article, new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)shared["changeset"]);
        (await LeaseAsync(agent, article, new JsonObject { ["target"] = "elsewhere" })).Problem(HttpStatusCode.BadRequest, "usage", "badInput");

        // Releasing without a changeset releases the agent's changeset's lease; the shared one is released by name.
        var released = (await agent.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)released["released"]!);
        Assert.Equal(layer, (string?)released["changeset"]);
        Assert.True((bool)(await agent.PostJson($"entries/{article}/leases/release", new JsonObject { ["locale"] = "en", ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json["released"]!);

        // A person's lease stays on the shared draft.
        using var kari = await ClientAsync(host, Kari);
        Assert.Null((string?)(await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json["changeset"]);
    }

    [Fact]
    public async Task A_person_is_told_of_a_takeover_only_when_it_was_their_own_lease_not_their_agents()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var agent = await AgentAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);

        // Kari's agent holds the shared draft; Ola takes it over from the agent.
        (await LeaseAsync(agent, article, new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await LeaseAsync(ola, article, new JsonObject { ["takeOver"] = true })).Expect(HttpStatusCode.OK);

        // Kari herself never held it: she is told Ola has it, not that it was taken from her.
        var person = (await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)person["held"]!);
        Assert.False((bool)person["takenOver"]!);
        // The agent's renewal is told.
        var renewal = (await LeaseAsync(agent, article, new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)renewal["held"]!);
        Assert.True((bool)renewal["takenOver"]!);

        // And the other way round: taken from Kari, her agent isn't told.
        (await LeaseAsync(kari, article, new JsonObject { ["takeOver"] = true })).Expect(HttpStatusCode.OK);
        (await LeaseAsync(ola, article, new JsonObject { ["takeOver"] = true })).Expect(HttpStatusCode.OK);
        Assert.False((bool)(await LeaseAsync(agent, article, new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK).Json["takenOver"]!);
        Assert.True((bool)(await LeaseAsync(kari, article)).Expect(HttpStatusCode.OK).Json["takenOver"]!);
    }

    [Fact]
    public async Task Environment_sync_writes_through_a_blocking_lease_on_its_changeset()
    {
        await using var source = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(),
            configuration: new Dictionary<string, string?> { ["Aronia:EnvironmentName"] = "prod" });
        var author = await Entries.CreateAndPublishAsync(source, Entries.Author("Kari Writer"));
        var first = await WaitForFeedAsync(source, null, page => page.Items.Any(i => i.Entry == Guid.Parse(author)));

        await using var target = await StartAsync(blocking: true);
        // A push page into a sync changeset that stays open (a push publishes only when it is finished).
        var pushed = await target.ExecuteAsync(new SyncPush { Changes = first });
        var changeset = pushed.Changeset!.Value.ToString();
        using var kari = await ClientAsync(target, Kari);
        Assert.True((bool)(await LeaseAsync(kari, author, new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK).Json["held"]!);
        // Another actor's write there is refused, as blocking leases do.
        (await target.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["name"] = "Mine" } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "draftLeased");

        // The next page changes the same entry in the same changeset: sync isn't stopped by Kari's open form.
        (await source.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Nordmann" } })).Expect(HttpStatusCode.OK);
        (await source.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var second = await WaitForFeedAsync(source, first.Next, page => page.Items.Any(i => i.Entry == Guid.Parse(author) && (string?)i.Invariant?["name"] == "Kari Nordmann"));
        var next = await target.ExecuteAsync(new SyncPush { Changes = second });
        Assert.Equal("pushed", next.Step);
        var finished = await target.ExecuteAsync(new SyncPush { Changes = second with { Items = [] }, Finish = true });
        Assert.Equal("published", finished.Step);
        Assert.Equal("Kari Nordmann", (string?)(await target.Authoring.GetJson($"entries/{author}")).Expect(HttpStatusCode.OK).Json["fields"]!["name"]);
    }

    private static async Task<SyncChanges> WaitForFeedAsync(AroniaTestHost source, string? since, Func<SyncChanges, bool> shows)
    {
        await source.WaitForEventsAsync(Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var page = await source.ExecuteAsync(new GetSyncChanges { Limit = 500, Since = since });
            if (shows(page))
            {
                return page;
            }
            Assert.True(DateTime.UtcNow < deadline, "the source's change feed shows the change");
            await Task.Delay(50, Ct);
        }
    }

    [Fact]
    public async Task A_lease_on_an_entry_that_is_gone_is_not_found_not_a_server_error()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        var now = host.Clock.GetUtcNow();
        var lease = new LeaseRow(Guid.CreateVersion7(), "en", null, "", new ActorRef(ActorKind.User, Kari, null), false, null, null, now, now, now.AddMinutes(2));
        var problem = await Assert.ThrowsAsync<ProblemException>(async () => await session.Content.InsertLeaseAsync(lease, Ct));
        Assert.Equal(ProblemCode.NotFound, problem.Problem.Code);
        Assert.Equal("entry", problem.Problem.Reason);
    }

    [Fact]
    public async Task Publishings_field_problems_name_their_entry_and_locale()
    {
        await using var host = await StartAsync();
        var (author, root) = await Entries.DocsRootAsync(host);
        var shared = await Entries.CreateAndPublishAsync(host, Entries.Article("problems-shared", "Shared", author, parent: root));
        var inChangeset = await Entries.CreateAndPublishAsync(host, Entries.Article("problems-changeset", "In a changeset", author, parent: root));

        // The publish dry run of a shared draft missing its heading in English.
        (await host.Authoring.PatchJson($"entries/{shared}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["heading"] = "" } })).Expect(HttpStatusCode.OK);
        var refused = (await host.Authoring.PostJson($"entries/{shared}/publish?dryRun=true", new JsonObject())).Problem(HttpStatusCode.UnprocessableEntity, "validation", "requiredMissing");
        var error = Assert.Single(refused["errors"]!.AsArray(), e => (string?)e!["pointer"] == "/fields/heading")!;
        Assert.Equal(shared, (string?)error["entry"]);
        Assert.Equal("en", (string?)error["locale"]);

        // A changeset's validation names the entry and locale the same way; an invariant field names no locale.
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Problems" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{inChangeset}", new JsonObject { ["locale"] = "en", ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "" }, ["unset"] = new JsonArray("publishedOn") })).Expect(HttpStatusCode.OK);
        var validation = (await host.Authoring.PostJson($"changesets/{changeset}/validate")).Expect(HttpStatusCode.OK).Json;
        Assert.False((bool)validation["valid"]!);
        var errors = validation["problem"]!["errors"]!.AsArray();
        var heading = Assert.Single(errors, e => (string?)e!["pointer"] == "/fields/heading")!;
        Assert.Equal(inChangeset, (string?)heading["entry"]);
        Assert.Equal("en", (string?)heading["locale"]);
        var publishedOn = Assert.Single(errors, e => (string?)e!["pointer"] == "/fields/publishedOn")!;
        Assert.Equal(inChangeset, (string?)publishedOn["entry"]);
        Assert.Null(publishedOn["locale"]);
    }
}
