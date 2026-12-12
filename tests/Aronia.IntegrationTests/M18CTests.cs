using System.Net;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>M18-C: what the admin's System section needs from the core (docs/spec/13-admin.md#system).</summary>
public sealed class M18CTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<Guid> SessionAsync(AroniaTestHost host, bool steppedUp)
    {
        var now = host.Clock.GetUtcNow();
        var session = Guid.CreateVersion7(now);
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, name, created_at) VALUES ('local-developer', 'Local developer', $1) ON CONFLICT DO NOTHING", now);
        await Database.ExecuteAsync(host, $"""
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at, stepped_up_at, step_up_method)
            VALUES ($1, 'local-developer', $2, 'passkey', $3, $3, $4, {(steppedUp ? "$3, 'passkey'" : "NULL, NULL")})
            """, session, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), now, now.AddHours(1));
        return session;
    }

    [Fact]
    public async Task A_destructive_run_from_a_session_needs_a_step_up_and_a_token_without_one_does_not()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>());
        var run = new RunJob { Job = "versions.prune", AllowDestructive = true };

        var plain = await SessionAsync(host, steppedUp: false);
        var refused = await Assert.ThrowsAsync<ProblemException>(async () =>
            await host.Executor.ExecuteAsync(run, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = plain }), Ct));
        Assert.Equal("stepUpRequired", refused.Problem.Reason);
        Assert.Equal(ChangesetsStepUp(RunJobPath), (string?)refused.Problem.Extensions?["stepUp"]);

        // A job that removes nothing needs no step-up from a session.
        await host.Executor.ExecuteAsync(new RunJob { Job = "retention.expired" }, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = plain }), Ct);

        var stepped = await SessionAsync(host, steppedUp: true);
        var queued = await host.Executor.ExecuteAsync(run, new ExecutionOptions(Actor.LocalDeveloper("aronia-admin") with { SessionId = stepped }), Ct);
        Assert.Equal("queued", queued.State);

        // A token (the CLI's, a service's) has no session: allowDestructive is its confirmation.
        (await host.Authoring.PostJson("jobs/versions.prune/run", new System.Text.Json.Nodes.JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.Accepted);
    }

    private const string RunJobPath = "/admin/system/jobs";

    private static string ChangesetsStepUp(string path) => "/auth/step-up?return=" + Uri.EscapeDataString(path);

    [Fact]
    public async Task Jobs_list_says_whether_a_restored_database_holds_jobs_back_and_webhooks_say_since_when_they_fail()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>());
        Assert.False((bool)(await host.Authoring.GetJson("jobs")).Expect(HttpStatusCode.OK).Json["restored"]!);
        var webhook = (string)(await host.Authoring.PostJson("webhooks", new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "failing", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new System.Text.Json.Nodes.JsonArray("entry.published"),
        })).Expect(HttpStatusCode.Created).Json["webhook"]!["id"]!;
        Assert.Null((await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json["failingSince"]);
        await Database.ExecuteAsync(host, "UPDATE aronia.webhooks SET failures = 3, failing_since = '2027-01-01T00:00:00Z' WHERE id = $1::uuid", webhook);
        Assert.Equal("2027-01-01T00:00:00Z", (string?)(await host.Authoring.GetJson($"webhooks/{webhook}")).Expect(HttpStatusCode.OK).Json["failingSince"]);

        await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.NewGuid());
        await using var restored = await host.RestartAsync();
        Assert.True((bool)(await restored.Authoring.GetJson("jobs")).Expect(HttpStatusCode.OK).Json["restored"]!);
    }

    [Fact]
    public async Task A_refused_filter_or_selection_points_at_its_field()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<TestModel.MainSite>());
        async Task<string?> PointerOf(System.Text.Json.Nodes.JsonObject extra)
        {
            var input = new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = "docs", ["url"] = "http://127.0.0.1:9/hook", ["events"] = new System.Text.Json.Nodes.JsonArray("entry.published"), ["include"] = "document",
            };
            foreach (var (key, value) in extra) input[key] = value?.DeepClone();
            var problem = (await host.Authoring.PostJson("webhooks?dryRun=true", input)).Expect(HttpStatusCode.BadRequest).Json;
            return (string?)problem["errors"]?[0]?["pointer"] ?? "";
        }
        Assert.StartsWith("/where", await PointerOf(new() { ["where"] = new System.Text.Json.Nodes.JsonObject { ["nosuchfield"] = new System.Text.Json.Nodes.JsonObject { ["eq"] = 1 } } }));
        Assert.StartsWith("/select", await PointerOf(new() { ["select"] = "heading(" }));
        Assert.StartsWith("/types", await PointerOf(new() { ["types"] = new System.Text.Json.Nodes.JsonArray("nosuchtype") }));
    }
}
