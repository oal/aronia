using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Aronia.Operations.Tokens;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// Fixes from the M10-B2 verification (M10-C1): a token the local developer stored signs in only on a development host
/// (a development database restored on a staging host grants nothing through it), and a write that would create a variant
/// in a changeset that deletes the entry is refused like any other draft of a part it takes down.
/// </summary>
public sealed class M10C1FixTests
{
    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>());

    private static Action<HttpRequestMessage> Bearer(string token) => r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

    [Fact]
    public async Task A_local_developer_token_in_a_restored_development_database_signs_in_only_on_a_development_host()
    {
        var host = await StartAsync();
        try
        {
            // What aronia login against a development host stores: a token of the local developer.
            var token = (await host.ExecuteAsync(new CreateToken { Name = "aronia login", Scopes = ["content:read", "admin"] })).Secret!;
            (await host.Authoring.GetJson("status", Bearer(token))).Expect(HttpStatusCode.OK);
            // A service token it made (refused too since M10-C2: nothing the local developer made works outside development).
            var service = (await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "admin"], Roles = ["admin"] })).Secret!;

            // The development database restored on a staging host: the token signs in to nothing there.
            host = await host.RestartAsync(new Dictionary<string, string?> { ["Aronia:Environment"] = "staging", ["Aronia:Authoring:DevelopmentToken"] = null });
            var refused = await host.Authoring.GetJson("status", Bearer(token));
            refused.Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
            Assert.Contains("development only", (string?)refused.Json["detail"], StringComparison.Ordinal);
            (await host.Authoring.GetJson("status", Bearer(service))).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "invalidToken");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_source_refusing_with_an_endless_body_fails_the_step_at_once_quoting_its_start()
    {
        await using var receiver = await FakeReceiver.StartAsync();
        receiver.Respond = async context =>
        {
            context.Response.StatusCode = 502;
            var chunk = System.Text.Encoding.UTF8.GetBytes(new string('x', 64 * 1024));
            // Endless, as far as the target can tell (until it hangs up, or a minute passes).
            var until = DateTime.UtcNow.AddMinutes(1);
            try
            {
                while (DateTime.UtcNow < until && !context.RequestAborted.IsCancellationRequested)
                {
                    await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        };
        await using var target = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Sync:Sources:prod:Url"] = receiver.Address.ToString(),
            ["Aronia:Sync:Sources:prod:Token"] = "aru_unused",
            ["Aronia:Sync:Timeout"] = "00:00:20",
        });
        var started = System.Diagnostics.Stopwatch.StartNew();
        var refused = (await target.Authoring.PostJson("sync/pull", new JsonObject { ["source"] = "prod" })).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "syncSourceUnavailable");
        Assert.Contains("answered 502", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"took {started.Elapsed}");
    }

    [Fact]
    public async Task A_changeset_that_deletes_an_entry_cannot_create_a_variant_of_it()
    {
        await using var host = await StartAsync();
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Remove Kari" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PostJson($"entries/{kari}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        // nb has no variant yet: writing it would draft a part the changeset takes down.
        (await host.Authoring.PatchJson($"entries/{kari}", new JsonObject { ["changeset"] = changeset, ["locale"] = "nb", ["set"] = new JsonObject { ["bio"] = "Skriver." } }))
            .Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.parts WHERE entry_id = $1 AND locale = 'nb'", Guid.Parse(kari)));
    }
}
