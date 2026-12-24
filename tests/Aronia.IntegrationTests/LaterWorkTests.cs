using System.Net;
using System.Text.Json.Nodes;
using Aronia.Operations.Changesets;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>Work that acts later follows the credential it was made with, however long after its expiry that is revoked.</summary>
public sealed partial class RemoteMcpTests
{
    [Theory]
    [InlineData("rotate-secret")]
    [InlineData("delete")]
    [InlineData(null)]
    public async Task A_changeset_a_service_client_scheduled_follows_its_secret_after_the_token_expired(string? how)
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var created = (await host.Authoring.PostJson("clients", new JsonObject
        {
            ["name"] = "Pipeline", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("content:read", "content:write", "content:publish"),
        })).Expect(HttpStatusCode.Created).Json;
        var client = ((string)created["client"]!["id"]!, (string)created["secret"]!);
        var (_, issued) = await TokenAsync(setup, ClientCredentials(client));
        string changeset;
        using (var ci = host.CreateAuthoringClient((string)issued["access_token"]!))
        {
            changeset = (string)(await ci.PostJson("changesets", new JsonObject { ["title"] = "Monday" })).Expect(HttpStatusCode.Created).Json["id"]!;
            (await ci.PostJson("entries", new JsonObject { ["type"] = "author", ["changeset"] = changeset, ["fields"] = new JsonObject { ["name"] = "Scheduled" } }))
                .Expect(HttpStatusCode.Created);
            (await ci.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddDays(5) })).Expect(HttpStatusCode.OK);
        }
        // Another token of the client's, which nothing waits on.
        await TokenAsync(setup, ClientCredentials(client));
        Assert.Equal(2, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE kind = 'oauth'"));

        host.Clock.Advance(TimeSpan.FromDays(3));
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.PruneExpiredAsync(host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(1, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE kind = 'oauth'"));
        if (how is not null)
        {
            (await host.Authoring.PostJson($"clients/{client.Item1}/{how}")).Expect(HttpStatusCode.OK);
        }

        host.Clock.Advance(TimeSpan.FromDays(3));
        await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct);
        var row = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(how is null ? "published" : "failed", (string?)row["state"]);
        Assert.Equal(how is null ? null : "tokenRevoked", (string?)row["failure"]?["reason"]);

        // Nothing waits on it any more.
        await using (var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await session.Operations.PruneExpiredAsync(host.Clock.GetUtcNow(), Ct);
            await session.CommitAsync(Ct);
        }
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE kind = 'oauth'"));
    }
}

/// <summary>What a write asks about its credential as it begins, and who a resumed run acts as.</summary>
public sealed class LaterWorkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_service_tokens_write_that_begins_after_its_revoke_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "content:write"], Roles = ["editor"] });
        using var deploy = host.CreateAuthoringClient(token.Secret);
        (await deploy.PostJson("changesets", new JsonObject { ["title"] = "Before" })).Expect(HttpStatusCode.Created);

        // The request is authenticated from its headers; its body comes after the token was revoked.
        using var request = new HttpRequestMessage(HttpMethod.Post, "changesets")
        {
            Content = new LateContent(() => host.ExecuteAsync(new RevokeToken { Token = token.Token.Id }), """{"title":"After"}"""u8.ToArray()),
        };
        using var response = await deploy.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("tokenRevoked", (string?)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["reason"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE title = 'After'"));
    }

    private sealed class LateContent(Func<Task> before, byte[] body) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            // The first byte lets the host begin; the rest comes after what happens meanwhile.
            await stream.WriteAsync(body.AsMemory(0, 1));
            await stream.FlushAsync();
            await Task.Delay(300);
            Task meanwhile;
            using (ExecutionContext.SuppressFlow())
            {
                meanwhile = Task.Run(before);
            }
            await meanwhile;
            await stream.WriteAsync(body.AsMemory(1));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            Headers.ContentType = new("application/json");
            return false;
        }
    }

    [Fact]
    public async Task A_run_someone_resumes_goes_on_as_them()
    {
        await using var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Plans:DryRunStepLimit"] = "3",
            ["Aronia:Plans:ChunkSize"] = "2",
            ["Aronia:Access:Grants:vic@example.com:Roles:0"] = "editor",
        });
        await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ('vic@example.com', 'vic@example.com', 'Vic', $1)", host.Clock.GetUtcNow());
        var vic = new ExecutionOptions(Actor.ForUser("vic@example.com", host.Services.GetRequiredService<AccessOptions>(), ["*"]));
        var first = await host.Executor.ExecuteAsync(new CreateToken { Name = "Vic's laptop" }, vic, Ct);
        var second = await host.Executor.ExecuteAsync(new CreateToken { Name = "Vic's desktop" }, vic, Ct);
        using var one = host.CreateAuthoringClient(first.Secret);
        using var two = host.CreateAuthoringClient(second.Secret);
        JsonObject Plan() => new()
        {
            ["plan"] = new JsonObject
            {
                ["version"] = 1, ["namespace"] = "4f0c1a2e-0b7d-4e7a-9a3e-2c1f0d9b8a7c",
                ["changeset"] = new JsonObject { ["title"] = "Authors" },
                ["steps"] = new JsonArray([.. Enumerable.Range(0, 5).Select(i =>
                    (JsonNode)new JsonObject { ["create"] = "author", ["key"] = $"r{i}", ["fields"] = new JsonObject { ["name"] = $"Author {i}" } })]),
            },
        };
        var run = Guid.Parse((string)(await one.PostJson("plans/apply", Plan())).Expect(HttpStatusCode.Accepted).Json["run"]!["id"]!);
        await host.ExecuteAsync(new RevokeToken { Token = first.Token.Id });
        await host.Services.GetRequiredService<Aronia.Plans.RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("failed", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.runs WHERE id = $1", run));

        (await two.PostJson("plans/apply", Plan())).Expect(HttpStatusCode.Accepted);
        await host.Services.GetRequiredService<Aronia.Plans.RunProcessor>().RunPendingAsync(Ct);
        Assert.Equal("succeeded", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.runs WHERE id = $1", run));
    }

    private static async Task<(AroniaTestHost Host, HttpClient Publisher)> PublisherAsync()
    {
        // Publishes, and neither deletes nor makes anything more public.
        var host = await Hosts.StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Access:Roles:publisher:0"] = "content.read", ["Aronia:Access:Roles:publisher:1"] = "content.write", ["Aronia:Access:Roles:publisher:2"] = "content.publish",
            ["Aronia:Access:Roles:publisher:3"] = "changesets.approve",
        });
        var token = await host.ExecuteAsync(new CreateToken { Name = "Publisher", Kind = "service", Scopes = ["admin"], Roles = ["publisher"] });
        return (host, host.CreateAuthoringClient(token.Secret));
    }

    private static async Task<string> ChangesetAsync(AroniaTestHost host, string title) =>
        (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created).Json["id"]!;

    private static Task<Reply> ScheduleAsync(AroniaTestHost host, HttpClient client, string changeset, double hours) =>
        client.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(hours) });

    [Fact]
    public async Task Scheduling_a_changeset_that_deletes_needs_the_right_to_delete_as_publishing_it_does()
    {
        var (host, publisher) = await PublisherAsync();
        await using var _ = host;
        using var client = publisher;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var changeset = await ChangesetAsync(host, "Leaving");
        (await host.Authoring.PostJson($"entries/{author}/delete", new JsonObject { ["changeset"] = changeset })).Expect(HttpStatusCode.OK);

        (await publisher.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ScheduleAsync(host, publisher, changeset, 1)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ScheduleAsync(host, host.Authoring, changeset, 1)).Expect(HttpStatusCode.OK);
        // Stopping it publishes nothing, and deletes nothing.
        (await publisher.PostJson($"changesets/{changeset}/unschedule")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        (await publisher.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Keep it." })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Scheduling_a_changeset_that_makes_an_entry_public_needs_the_right_to_as_publishing_it_does()
    {
        var (host, publisher) = await PublisherAsync();
        await using var _ = host;
        using var client = publisher;
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        (await host.Authoring.PostJson($"entries/{author}/visibility", new JsonObject { ["visibility"] = new JsonArray("signedIn") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);
        var opening = await ChangesetAsync(host, "Opening");
        (await host.Authoring.PostConfirmed($"entries/{author}/visibility", new JsonObject { ["visibility"] = new JsonArray("public"), ["changeset"] = opening })).Expect(HttpStatusCode.OK);

        (await publisher.PostJson($"changesets/{opening}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ScheduleAsync(host, publisher, opening, 1)).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await ScheduleAsync(host, host.Authoring, opening, 1)).Expect(HttpStatusCode.OK);

        // An edit due after the entry was opened opens nothing.
        var edit = await ChangesetAsync(host, "Edit");
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = edit, ["set"] = new JsonObject { ["name"] = "Kari N." } })).Expect(HttpStatusCode.OK);
        (await ScheduleAsync(host, publisher, edit, 2)).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_write_that_names_another_sites_entry_is_refused_as_for_one_that_doesnt_exist()
    {
        await using var host = await Hosts.StartAsync();
        var home = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main"));
        var page = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("other", site: "main", parent: home));
        var gone = await Entries.CreateAsync(host, Entries.LandingPage("gone", site: "main", parent: home));
        (await host.Authoring.PostConfirmed($"entries/{gone}/delete")).Expect(HttpStatusCode.OK);
        var (author, root) = await Entries.DocsRootAsync(host);
        var nothing = Guid.CreateVersion7().ToString();

        var access = host.Services.GetRequiredService<AccessOptions>();
        var limited = new ExecutionOptions(Actor.ForUser("nils@example.com", access, ["*"]).WithGrants([new GrantedRole("editor", new GrantLimits { Site = "docs" })], access));
        async Task<string> RefusedAsync(string target, string? parent, JsonObject? extra)
        {
            var body = Entries.Article("x", "X", author, parent: parent ?? root, extra: extra);
            var problem = await Assert.ThrowsAsync<ProblemException>(async () => await host.Executor.ExecuteAsync(
                System.Text.Json.JsonSerializer.Deserialize(body, Aronia.Json.AroniaJson.Context.CreateEntry)!, limited, Ct));
            Assert.Null(problem.Problem.Extensions);
            return $"{problem.Problem.Code} {problem.Problem.Reason} {problem.Problem.Detail} {problem.Problem.Hint} {string.Join(";", (problem.Problem.Errors ?? []).Select(e => e.Pointer + e.Code + e.Message))}"
                .Replace(target, "…", StringComparison.Ordinal);
        }

        foreach (var other in new[] { page, gone })
        {
            Assert.Equal(await RefusedAsync(nothing, null, new JsonObject { ["related"] = nothing }), await RefusedAsync(other, null, new JsonObject { ["related"] = other }));
            Assert.Equal(await RefusedAsync(nothing, null, new JsonObject { ["author"] = nothing }), await RefusedAsync(other, null, new JsonObject { ["author"] = other }));
            Assert.Equal(await RefusedAsync(nothing, nothing, null), await RefusedAsync(other, other, null));
        }
        // Whoever reads that site is told what is wrong.
        (await host.Authoring.PostJson("entries", Entries.Article("x", "X", author, parent: root, extra: new JsonObject { ["related"] = page })))
            .Problem(HttpStatusCode.UnprocessableEntity, "validation", "crossSite");
        (await host.Authoring.PostJson("entries", Entries.Article("x", "X", author, parent: page))).Problem(HttpStatusCode.UnprocessableEntity, "validation", "notAllowedChild");
    }
}
