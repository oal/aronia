using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Statistics;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;
using Aronia.Webhooks;

namespace Aronia.IntegrationTests;

/// <summary>
/// Restored-mode detection (M10-B, docs/spec/11-dx-testing.md#environment-sync): the first host stamps its database with
/// its environment's name and kind; a host started against a database stamped by another environment (a restored copy)
/// runs no job, dispatches and sends no webhook, sends no email, and reports it in system.status, until
/// environment.adopt makes the database its own, which disables the restored webhooks, drops their deliveries, fails
/// queued job runs and moves the webhook consumer past what came before. A production environment's policy keeps
/// outbound work on.
/// </summary>
public sealed class RestoredModeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static async Task RestoreFromProductionAsync(AroniaTestHost host, Guid id) =>
        await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", id);

    [Fact]
    public async Task The_first_host_stamps_the_database_and_a_host_of_another_environment_runs_nothing_outbound_until_it_adopts_it()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        var host = await StartAsync();
        try
        {
            // Stamped by the first host: this environment's (development, named as its kind).
            var status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("no", (string?)status["restored"]);
            Assert.Equal("development", (string?)status["identity"]!["name"]);
            Assert.False((bool)status["identity"]!["restored"]!);
            var webhook = (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "front-end", ["url"] = receiver.Url("hook"), ["events"] = new JsonArray("*") }))
                .Expect(HttpStatusCode.Created).Json["webhook"]!;

            // A copy of production restored here: the next start finds another environment's identity.
            var production = Guid.CreateVersion7();
            await RestoreFromProductionAsync(host, production);
            host = await host.RestartAsync();
            status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("restored", (string?)status["restored"]);
            Assert.Equal("prod", (string?)status["identity"]!["name"]);
            Assert.Equal(production.ToString(), (string?)status["identity"]!["id"]);
            Assert.False((bool)status["identity"]!["outboundOn"]!);
            Assert.True((bool)(await host.Authoring.GetJson("meta")).Expect(HttpStatusCode.OK).Json["restored"]!);

            // Nothing goes out: jobs don't run (a queued run waits), webhooks aren't dispatched or sent, no email.
            var run = (await host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted).Json;
            var scheduler = host.Services.GetRequiredService<JobScheduler>();
            Assert.Equal(0, await scheduler.RunPendingAsync(Ct));
            host.Clock.Advance(TimeSpan.FromHours(2));
            Assert.Equal(0, await scheduler.RunDueAsync(Ct));
            Assert.Equal("queued", (string?)(await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
            Assert.Equal(0, await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct));
            Assert.Equal(0, await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries"));
            Assert.Empty(receiver.Requests);
            // A test webhook is outbound too: refused while restored, dry run or real, and nothing reaches the receiver.
            (await host.Authoring.PostJson($"webhooks/{webhook["id"]}/test?dryRun=true"))
                .Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "restoredDatabase");
            (await host.Authoring.PostJson($"webhooks/{webhook["id"]}/test"))
                .Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "restoredDatabase");
            Assert.Empty(receiver.Requests);
            var invite = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "kari@example.com" }));
            invite.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "restoredDatabase");

            // Adopting makes it this environment's: a new id, this host's name and kind; the restored webhook is disabled
            // (it pointed at the other environment), the queued run failed, and the webhook consumer is past what came before.
            // It needs the confirm token from a dry run that shows what it turns off (and the dry run changes nothing).
            (await host.Authoring.PostJson("environment/adopt")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
            var dry = (await host.Authoring.PostJson("environment/adopt?dryRun=true")).Expect(HttpStatusCode.OK);
            Assert.Equal(1, (int)dry.Json["quieted"]!["webhooks"]!);
            Assert.Equal(1, (int)dry.Json["quieted"]!["jobRuns"]!);
            Assert.Equal(0, (int)dry.Json["quieted"]!["recoveryRequests"]!);
            Assert.Equal("restored", (string?)(await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json["restored"]);
            var adopted = (await host.Authoring.PostJson("environment/adopt", null, r => r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token")!)))
                .Expect(HttpStatusCode.OK).Json;
            Assert.Equal("development", (string?)adopted["name"]);
            Assert.NotEqual(production.ToString(), (string?)adopted["id"]);
            Assert.Equal(production.ToString(), (string?)adopted["adoptedFrom"]!["id"]);
            Assert.Equal(1, (int)adopted["quieted"]!["webhooks"]!);
            Assert.Equal(1, (int)adopted["quieted"]!["jobRuns"]!);
            Assert.Equal(1, await Database.CountEventsAsync(host, "environment.adopted"));
            status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("no", (string?)status["restored"]);
            Assert.Equal("failed", (string?)(await host.Authoring.GetJson($"jobs/runs/{run["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);
            var hook = (await host.Authoring.GetJson("webhooks")).Expect(HttpStatusCode.OK).Json["items"]![0]!;
            Assert.False((bool)hook["enabled"]!);
            Assert.Contains("restored from prod", (string?)hook["disabledReason"], StringComparison.Ordinal);
            // Adopting again changes nothing.
            Assert.Null((await host.Authoring.PostJson("environment/adopt")).Expect(HttpStatusCode.OK).Json["quieted"]);

            // Outbound work runs again: jobs run, and once the webhook is enabled again only what happens from now is sent.
            Assert.True(await scheduler.RunPendingAsync(Ct) >= 0);
            var second = (await host.Authoring.PostJson("jobs/retention.expired/run")).Expect(HttpStatusCode.Accepted).Json;
            Assert.Equal(1, await scheduler.RunPendingAsync(Ct));
            Assert.Equal("succeeded", (string?)(await host.Authoring.GetJson($"jobs/runs/{second["id"]}")).Expect(HttpStatusCode.OK).Json["state"]);
            (await host.Authoring.PatchJson($"webhooks/{webhook["id"]}", new JsonObject { ["enabled"] = true })).Expect(HttpStatusCode.OK);
            await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
            // Only the adoption's own event comes after it; nothing from before (the restored publish) is delivered.
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE state = 'pending' AND type <> 'environment.adopted'"));
            await Entries.CreateAndPublishAsync(host, Entries.LandingPage("about", "About", site: "docs"));
            await host.WaitForEventsAsync(Ct);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (receiver.Requests.IsEmpty)
            {
                Assert.True(DateTime.UtcNow < deadline, "the webhook delivery arrives");
                await host.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
                await host.Services.GetRequiredService<WebhookSender>().RunAsync(Ct);
                await Task.Delay(50, Ct);
            }
            Assert.All(receiver.Requests, r => Assert.DoesNotContain("\"home\"", r.Body, StringComparison.Ordinal));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Adopting_outside_production_revokes_the_copys_credentials_but_the_callers_own_unless_asked_to_keep_them()
    {
        // #5 of the v1 stress tests' open findings: a restored staging copy accepted production's tokens and sessions, and
        // adopting revoked none of them.
        var host = await StartAsync();
        try
        {
            async Task<string> TokenAsync(string name) =>
                (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["name"] = name, ["scopes"] = new JsonArray("content:read", "admin") }))
                    .Expect(HttpStatusCode.Created).Json["secret"]!;
            var caller = await TokenAsync("Operator");
            var other = await TokenAsync("Someone else");
            _ = (string)(await host.Authoring.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "Front end", ["site"] = "main" }))
                .Expect(HttpStatusCode.Created).Json["secret"]!;
            (await host.Authoring.PostJson("clients", new JsonObject { ["name"] = "Pipeline", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("content:read") }))
                .Expect(HttpStatusCode.Created);
            // An invitation not yet used (its link signs a person in), and a recovery link used before the copy was made.
            await Database.ExecuteAsync(host, """
                INSERT INTO aronia.users (id, email, created_at) VALUES ('kari@example.com', 'kari@example.com', now());
                INSERT INTO aronia.users (id, email, created_at) VALUES ('ola@example.com', 'ola@example.com', now());
                INSERT INTO aronia.user_links (token_hash, kind, user_id, email, created_at, expires_at, used_at)
                    VALUES ('\x02', 'recovery', 'kari@example.com', 'kari@example.com', now(), '2030-01-01', now()),
                           ('\x03', 'invitation', 'ola@example.com', 'ola@example.com', now(), '2030-01-01', NULL);
                INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at)
                    VALUES (uuidv7(), 'kari@example.com', '\x01', 'passkey', now(), now(), now() + interval '1 day');
                INSERT INTO aronia.authorizations (id, user_id, client_id, client_name, scopes, audience, created_at, expires_at)
                    VALUES (uuidv7(), 'kari@example.com', 'https://app.example.com/client.json', 'An app', '{content:read}', 'https://cms.example.com/mcp', now(), now() + interval '30 days');
                """);

            await RestoreFromProductionAsync(host, Guid.CreateVersion7());
            host = await host.RestartAsync();
            using var operatorClient = host.CreateAuthoringClient(caller);
            var dry = (await operatorClient.PostJson("environment/adopt?dryRun=true")).Expect(HttpStatusCode.OK);
            var quieted = dry.Json["quieted"]!;
            // The other personal token and the read token (the caller's own stays), the connection, the session, the secret.
            Assert.Equal(2, (int)quieted["tokens"]!);
            Assert.Equal(1, (int)quieted["connections"]!);
            Assert.Equal(1, (int)quieted["sessions"]!);
            Assert.Equal(1, (int)quieted["clientSecrets"]!);
            Assert.Equal(1, (int)quieted["links"]!);
            Assert.NotNull(quieted["keptToken"]);
            using var otherClient = host.CreateAuthoringClient(other);
            (await otherClient.GetJson("changesets")).Expect(HttpStatusCode.OK);
            var adopted = (await operatorClient.PostJson("environment/adopt", null, r => r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token")!)))
                .Expect(HttpStatusCode.OK).Json;
            Assert.Equal(2, (int)adopted["quieted"]!["tokens"]!);

            // The caller goes on; nothing else that came with the copy opens it.
            (await operatorClient.GetJson("changesets")).Expect(HttpStatusCode.OK);
            (await otherClient.GetJson("changesets")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE kind = 'read' AND revoked_at IS NOT NULL"));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.user_sessions WHERE revoked_at IS NULL"));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.authorizations WHERE revoked_at IS NULL"));
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.clients WHERE kind = 'service' AND secret_hash IS NOT NULL"));
            Assert.Equal(2, (int)(await Database.ScalarAsync(host, "SELECT (payload ->> 'tokensRevoked')::int FROM aronia.events WHERE type = 'environment.adopted'")));
            // The invitation's link expired (a new invitation on the copy makes a new one); the used link is as it was.
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.user_links WHERE used_at IS NULL AND expires_at > $1", host.Clock.GetUtcNow()));
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.user_links WHERE used_at IS NOT NULL AND expires_at > $1", host.Clock.GetUtcNow()));
            Assert.Equal(1, (int)(await Database.ScalarAsync(host, "SELECT (payload ->> 'linksExpired')::int FROM aronia.events WHERE type = 'environment.adopted'")));

            // Restored again, with keepCredentials: a token and an invitation made since stay.
            var kept = await TokenAsync("Kept");
            await Database.ExecuteAsync(host, """
                INSERT INTO aronia.user_links (token_hash, kind, user_id, email, created_at, expires_at, used_at)
                    VALUES ('\x04', 'invitation', 'ola@example.com', 'ola@example.com', now(), '2030-01-01', NULL);
                """);
            await RestoreFromProductionAsync(host, Guid.CreateVersion7());
            host = await host.RestartAsync();
            var keepDry = (await host.Authoring.PostJson("environment/adopt?dryRun=true", new JsonObject { ["keepCredentials"] = true })).Expect(HttpStatusCode.OK);
            Assert.Equal(0, (int)keepDry.Json["quieted"]!["tokens"]!);
            Assert.Equal(0, (int)keepDry.Json["quieted"]!["links"]!);
            Assert.Null(keepDry.Json["quieted"]!["keptToken"]);
            (await host.Authoring.PostJson("environment/adopt", new JsonObject { ["keepCredentials"] = true },
                r => r.Headers.Add("Aronia-Confirm-Token", keepDry.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
            using var keptClient = host.CreateAuthoringClient(kept);
            (await keptClient.GetJson("changesets")).Expect(HttpStatusCode.OK);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.user_links WHERE used_at IS NULL AND expires_at > $1", host.Clock.GetUtcNow()));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Adopting_on_a_production_host_stamps_the_database_again_and_quiets_nothing()
    {
        var configuration = new Dictionary<string, string?> { ["Aronia:Environment"] = "production", ["Aronia:EnvironmentName"] = "prod-eu", ["Aronia:Authoring:DevelopmentToken"] = null };
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: configuration);
        try
        {
            await host.ExecuteAsync(new Webhooks.CreateWebhook { Name = "front-end", Url = "https://hooks.example.com/aronia", Events = ["*"] });
            var run = await host.ExecuteAsync(new Jobs.RunJob { Job = "retention.expired" });
            // A backup of another production environment restored here (a recovery): outbound work stays on.
            await RestoreFromProductionAsync(host, Guid.CreateVersion7());
            host = await host.RestartAsync();
            var status = await host.ExecuteAsync(new GetSystemStatus());
            Assert.Equal("restoredOutboundOn", status.Restored);

            // Adopting stamps it with this host's identity and turns nothing off: no confirm token, the webhook stays enabled.
            var adopted = await host.ExecuteAsync(new AdoptEnvironment());
            Assert.Equal("prod-eu", adopted.Name);
            Assert.Equal(new AdoptionEffects(0, 0, 0, 0, 0, 0, 0, 0, 0), adopted.Quieted);
            Assert.Equal("no", (await host.ExecuteAsync(new GetSystemStatus())).Restored);
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhooks WHERE enabled"));
            Assert.NotEqual("failed", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.job_runs WHERE id = $1", run.Id));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task Operations_on_a_restored_database_read_its_environment_on_their_own_connection()
    {
        // #441: jobs.list, handlers.list and the statistics waited for a second connection to see whether the database was adopted meanwhile.
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddStatistics().WithSmallestBudget(),
            configuration: new Dictionary<string, string?> { ["Aronia:Statistics:Enabled"] = "true" });
        try
        {
            await RestoreFromProductionAsync(host, Guid.CreateVersion7());
            host = await host.RestartAsync();
            await using (await OneOperationsConnection.HoldAsync(host))
            {
                foreach (var path in new[] { "jobs", "handlers" })
                {
                    // Each reads it when it is due again.
                    host.Clock.Advance(TimeSpan.FromMinutes(1));
                    Assert.True((bool)(await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK).Json["restored"]!);
                }
                foreach (var path in new[] { "statistics/site?site=main", "statistics/findings?site=main" })
                {
                    host.Clock.Advance(TimeSpan.FromMinutes(1));
                    Assert.Equal("restored", (string?)(await host.Authoring.GetJson(path)).Expect(HttpStatusCode.OK).Json["collecting"]!["off"]);
                }
            }

            // Another replica adopts the database: an operation says so at once.
            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET name = 'development', kind = 'development'");
            Assert.False((bool)(await host.Authoring.GetJson("jobs")).Expect(HttpStatusCode.OK).Json["restored"]!);
            // So does what sends an email, on a host without a worker to notice it: all that is missing is a sender, which this host has none of.
            (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "emailUnavailable");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("production")] // Restored too, with outbound work on.
    public async Task Meta_says_that_another_replica_adopted_the_database(string environment)
    {
        var host = await StartAsync();
        try
        {
            await using var web = await host.StartReplicaAsync(new Dictionary<string, string?>
            {
                ["Aronia:Environment"] = environment,
                ["Aronia:Authoring:DevelopmentToken"] = null,
                ["Aronia:Access:Grants:operator@example.com:Roles:0"] = "admin",
            });
            using var client = web.CreateAuthoringClient(await web.Services.IssueUserTokenAsync("operator@example.com", "Operator", ["admin"], Ct));
            Assert.True((bool)(await client.GetJson("meta")).Expect(HttpStatusCode.OK).Json["restored"]!);

            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET name = $1, kind = $1", environment);
            Assert.False((bool)(await client.GetJson("meta")).Expect(HttpStatusCode.OK).Json["restored"]!);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_production_environment_reports_a_restored_database_and_keeps_outbound_work_on()
    {
        await using var host = await StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        // A database stamped by development, opened by a production host named prod-eu (a recovery from a copy, say).
        var production = new EnvironmentState(storage, host.Clock, NullLogger<EnvironmentState>.Instance, new HostInfo("production", ["web", "worker"]) { Name = "prod-eu" });
        await production.RunAsync(Ct);
        Assert.True(production.Restored);
        Assert.True(production.OutboundAllowed);
        Assert.True(await production.AllowsOutboundAsync(Ct));
        Assert.Equal("development", production.Stored!.Name);
        // Without a configured environment (a database prepared outside a host) nothing is stamped or checked.
        var none = new EnvironmentState(storage, host.Clock, NullLogger<EnvironmentState>.Instance);
        await none.RunAsync(Ct);
        Assert.False(none.Checked);
        Assert.True(none.OutboundAllowed);
        // A staging host on it is restored with outbound work off.
        var staging = new EnvironmentState(storage, host.Clock, NullLogger<EnvironmentState>.Instance, new HostInfo("staging", ["web"]));
        await staging.RunAsync(Ct);
        Assert.False(staging.OutboundAllowed);
        await Assert.ThrowsAsync<Problems.ProblemException>(() => staging.EnsureOutboundAsync("email", Ct).AsTask());
    }
}
