using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Presence (docs/spec/13-admin.md#presence): presence.report/leave/list, expiry, an agent's presence from its writes,
/// and the access filters.
/// </summary>
public sealed class PresenceTests
{
    private const string Kari = "kari@example.com";
    private const string Ola = "ola@example.com";
    private const string Limited = "limited@example.com";
    private const string LimitedEditor = "editor@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(bool live = true) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{Kari}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Ola}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{Limited}:Roles:0"] = "viewer",
            [$"Aronia:Access:Grants:{Limited}:Site"] = "main",
            [$"Aronia:Access:Grants:{LimitedEditor}:Roles:0"] = "editor",
            [$"Aronia:Access:Grants:{LimitedEditor}:Site"] = "main",
            ["Aronia:Live:Enabled"] = live ? "true" : "false",
        });

    private static async Task<HttpClient> ClientAsync(AroniaTestHost host, string user) =>
        host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync(user, user, ["content:read", "content:write"], Ct));

    private static async Task<string> ArticleAsync(AroniaTestHost host)
    {
        var (author, root) = await Entries.DocsRootAsync(host);
        return await Entries.CreateAndPublishAsync(host, Entries.Article("presence", "Presence", author, parent: root));
    }

    [Fact]
    public async Task Presence_is_reported_listed_refreshed_left_and_expires()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);

        var reported = (await kari.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(15, (int)reported["reportAfter"]!);
        Assert.Equal(host.Clock.GetUtcNow().AddSeconds(45), DateTimeOffset.Parse((string)reported["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));
        var list = (await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json;
        var item = Assert.Single(list["items"]!.AsArray());
        Assert.Equal(article, (string?)item!["entry"]);
        Assert.Equal("en", (string?)item["locale"]);
        Assert.Equal(Kari, (string?)item["actor"]!["id"]);
        Assert.Equal(Kari, (string?)item["name"]);
        Assert.False((bool)item["agent"]!);
        Assert.Null(item["changeset"]);

        // A renewal 15 seconds later moves the expiry; 46 seconds of silence lapse the row.
        host.Clock.Advance(TimeSpan.FromSeconds(15));
        var renewed = (await kari.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(host.Clock.GetUtcNow().AddSeconds(45), DateTimeOffset.Parse((string)renewed["expiresAt"]!, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));
        host.Clock.Advance(TimeSpan.FromSeconds(46));
        Assert.Empty((await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.presence"));
        (await host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<Aronia.Jobs.JobScheduler>().RunPendingAsync(Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.presence"));

        // Reporting again and leaving removes it at once.
        (await kari.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        Assert.Single((await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        var left = (await kari.PostJson($"entries/{article}/presence/leave", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)left["left"]!);
        Assert.Empty((await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.False((bool)(await kari.PostJson($"entries/{article}/presence/leave", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK).Json["left"]!);
    }

    [Fact]
    public async Task An_agents_write_shows_it_present_for_a_minute_and_its_reads_and_dry_runs_do_not()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        var access = host.Services.GetRequiredService<Aronia.Operations.Access.AccessOptions>();
        var agentToken = await host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(
            new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["content:read", "content:write"] },
            new ExecutionOptions(Actor.ForUser(Kari, access, ["content:read", "content:write"])), Ct);
        using var agent = host.CreateAuthoringClient(agentToken.Secret);

        // A read and a dry run show nothing.
        (await agent.GetJson($"entries/{article}")).Expect(HttpStatusCode.OK);
        (await agent.PatchJson($"entries/{article}?dryRun=true", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "Dry" } })).Expect(HttpStatusCode.OK);
        Assert.Empty((await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // An agent's real write goes to its own changeset and shows it present there.
        var written = (await agent.PatchJson($"entries/{article}", new JsonObject { ["locale"] = "en", ["set"] = new JsonObject { ["summary"] = "From Claude" } })).Expect(HttpStatusCode.OK).Json;
        var changeset = (string?)written["target"]!["changeset"]!["id"];
        Assert.NotNull(changeset);
        var list = (await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json;
        var item = Assert.Single(list["items"]!.AsArray());
        Assert.True((bool)item!["agent"]!);
        Assert.Equal(Kari, (string?)item["actor"]!["id"]);
        Assert.Equal("Claude", (string?)item["actor"]!["client"]);
        Assert.Equal(changeset, (string?)item["changeset"]);

        // It lapses after about a minute, and an agent cannot report or leave presence itself.
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Empty((await kari.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        (await agent.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
        (await agent.PostJson($"entries/{article}/presence/leave", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.Forbidden, "refused", "agentNotAllowed");
    }

    [Fact]
    public async Task Presence_in_an_entry_of_another_site_or_a_hidden_changeset_is_left_out()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        using var ola = await ClientAsync(host, Ola);
        using var limited = await ClientAsync(host, Limited);
        // A docs entry's presence is hidden from a reader limited to the main site.
        (await kari.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Expect(HttpStatusCode.OK);
        Assert.Single((await ola.GetJson($"presence?entry={article}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Empty((await limited.GetJson("presence")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());

        // Presence on a main-site entry, in a changeset that holds only a docs entry (so the limited reader cannot see it), is hidden too.
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("shown-presence", "Shown", site: "main"));
        var changeset = await Cs.CreateAsync(host, "Private");
        (await Cs.PatchAsync(host, article, changeset, new JsonObject { ["summary"] = "In the private changeset" }, "en")).Expect(HttpStatusCode.OK);
        (await limited.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.NotFound);
        (await kari.PostJson($"entries/{page}/presence", new JsonObject { ["locale"] = "en", ["changeset"] = changeset })).Expect(HttpStatusCode.OK);
        Assert.Empty((await limited.GetJson($"presence?entry={page}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Single((await ola.GetJson($"presence?entry={page}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task Presence_report_on_an_entry_outside_a_limited_grant_is_not_found()
    {
        await using var host = await StartAsync();
        var article = await ArticleAsync(host);
        using var limited = await ClientAsync(host, LimitedEditor);
        (await limited.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" }))
            .Problem(HttpStatusCode.NotFound, "not_found", "entry");
    }

    [Fact]
    public async Task Presence_and_the_live_stream_can_be_turned_off_while_field_claims_still_work()
    {
        await using var host = await StartAsync(live: false);
        var article = await ArticleAsync(host);
        using var kari = await ClientAsync(host, Kari);
        (await kari.PostJson($"entries/{article}/presence", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.Forbidden, "refused", "liveOff");
        (await kari.GetJson("presence")).Problem(HttpStatusCode.Forbidden, "refused", "liveOff");
        (await kari.PostJson($"entries/{article}/presence/leave", new JsonObject { ["locale"] = "en" })).Problem(HttpStatusCode.Forbidden, "refused", "liveOff");
        (await kari.GetJson("live")).Problem(HttpStatusCode.Forbidden, "refused", "liveOff");
        // Field claims do not depend on the live option.
        var claimed = (await kari.PostJson($"entries/{article}/leases", new JsonObject { ["locale"] = "en", ["field"] = "heading" })).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)claimed["held"]!);
        Assert.Equal("heading", (string?)claimed["field"]);
    }
}
