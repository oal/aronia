using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>What ends with a credential (docs/spec/09-security.md#identity), also when something is made or done with it at that moment.</summary>
public sealed partial class RemoteMcpTests
{
    private const string Ola = "ola@example.com";

    /// <summary>Starts work outside the test's own session (which SQLite would have it join) and waits until it waits for that one.</summary>
    private static async Task<Task<T>> StartWaitingAsync<T>(AroniaTestHost host, Func<Task<T>> work)
    {
        Task<T> started;
        using (ExecutionContext.SuppressFlow())
        {
            started = Task.Run(work, Ct);
        }
        if (SqliteTestStorage.Selected)
        {
            // Who waits for the right to write isn't counted there.
            await Task.Delay(300, Ct);
        }
        else
        {
            var until = DateTime.UtcNow.AddSeconds(10);
            while (!await TestDb.WaitsForLockAsync(host))
            {
                Assert.True(DateTime.UtcNow < until, "nothing waited");
                await Task.Delay(10, Ct);
            }
        }
        Assert.False(started.IsCompleted, "it didn't wait");
        return started;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_consent_that_waited_for_the_persons_disabling_makes_no_connection(bool device)
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        var host = setup.Host;
        using var reviewer = await ReviewerAsync(setup);
        var server = host.Services.GetRequiredService<AuthorizationServer>();
        var storage = host.Services.GetRequiredService<IStorage>();
        var issuer = host.Address!.ToString().TrimEnd('/');

        var (id, binding) = device
            ? await server.BeginDeviceAsync(issuer, (await server.DeviceAuthorizeAsync(issuer, p => p == "client_id" ? AuthorizationServer.CliClientId(issuer) : null, _ => false, null, Ct)).UserCode, null, Ct)
            : await server.BeginAsync(new AuthorizeRequest(new OAuthClient(setup.ClientId, "Claude", "localhost", null, null, [setup.RedirectUri]), setup.RedirectUri, null,
                new string('a', 43), [Scopes.ContentRead], TokenAudiences.Mcp, AuthorizationServer.Resources(issuer)[TokenAudiences.Mcp], issuer, FirstParty: false), Ct);
        await server.BindUserAsync(id, Ola, Ct);
        var pending = await server.GetPendingAsync(id, binding, issuer, Ct);

        // The consent has seen that they may, and waits for whoever is disabling them.
        Task<string> approving;
        await using (var disabling = await storage.BeginAsync(Ct))
        {
            await disabling.Identity.LockUserAccessAsync(Ola, exclusive: true, Ct);
            approving = await StartWaitingAsync(host, async () =>
            {
                if (!device)
                {
                    return await server.ApproveAsync(pending, [], Ct);
                }
                await server.ApproveDeviceAsync(pending, [], Ct);
                return "";
            });
            await disabling.Identity.SetUserDisabledAsync(Ola, host.Clock.GetUtcNow(), Ct);
            await disabling.Identity.RevokeUserAccessAsync(Ola, host.Clock.GetUtcNow(), keepSession: null, Ct);
            await disabling.CommitAsync(Ct);
        }
        var refused = await Assert.ThrowsAsync<OAuthClientException>(() => approving);
        Assert.Equal("access_denied", refused.Error);

        // Enabled again, they sign in again: nothing was waiting for them.
        (await host.Authoring.PostJson($"users/{Ola}/enable")).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await CountAsync(setup, $"SELECT count(*) FROM aronia.authorizations WHERE user_id = '{Ola}' AND revoked_at IS NULL"));
    }

/// <summary>Work done as a stored actor, and secrets in stored results.</summary>
public sealed class TokenLifetimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Work_that_counts_on_a_token_starts_over_when_it_is_revoked_before_the_commit()
    {
        await using var host = await Hosts.StartAsync();
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "content:write"], Roles = ["editor"] });
        var actor = new Actor(ActorKind.Service, "service:" + token.Token.Id, "Deploy", "Deploy", ["content:read", "content:write"]) { TokenId = token.Token.Id };
        var input = new CreateChangeset { Title = "Nightly" };
        var operation = host.Services.GetRequiredService<OperationCatalog>().Get(typeof(CreateChangeset));

        // A chunk of a run: its actor is checked as it begins, and the token revoked while it works.
        var attempts = 0;
        var refused = await Assert.ThrowsAsync<ProblemException>(() => host.Executor.RunInTransactionAsync(operation, actor, input, async (ctx, ct) =>
        {
            attempts++;
            // Someone else's call, which on SQLite would join this one's session if it were made from here.
            Task revoking;
            using (ExecutionContext.SuppressFlow())
            {
                revoking = Task.Run(() => host.ExecuteAsync(new RevokeToken { Token = token.Token.Id }), Ct);
            }
            await revoking;
            await operation.Invoke(host.Services, input, ctx, ct);
        }, Ct));
        Assert.Equal("tokenRevoked", refused.Problem.Reason);
        Assert.Equal(1, attempts);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.changesets WHERE title = 'Nightly'"));
    }

    [Fact]
    public async Task Work_that_counts_on_a_token_commits_while_others_are_used_and_made()
    {
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Roles = ["editor"] });
        await using var work = await storage.BeginAsync(Ct);
        Assert.NotNull(await work.Operations.RelyOnTokenAsync(token.Token.Id, Ct));
        await using (var using_ = await storage.BeginAsync(Ct))
        {
            // Its last use, which a request notes whenever it likes, waits for nothing of the work's.
            await using_.Operations.TouchTokenAsync(token.Token.Id, host.Clock.GetUtcNow(), Ct);
            await using_.CommitAsync(Ct);
        }
        await host.ExecuteAsync(new CreateToken { Name = "Another", Kind = "service", Roles = ["viewer"] });
        await work.Operations.LockTokensAsync(Ct);
        await work.CommitAsync(Ct);
    }

    [Fact]
    public async Task A_secret_shown_once_is_not_kept_for_a_retry()
    {
        await using var host = await Hosts.StartAsync();
        async Task<JsonObject> TwiceAsync(string path, JsonObject? body, string key)
        {
            var first = (await host.Authoring.PostJson(path, body?.DeepClone(), r => r.Headers.Add("Idempotency-Key", key))).Json;
            var secret = (string)first["secret"]!;
            Assert.NotEmpty(secret);
            var again = await host.Authoring.PostJson(path, body?.DeepClone(), r => r.Headers.Add("Idempotency-Key", key));
            Assert.Equal("true", again.Header("Aronia-Idempotent-Replay"));
            Assert.Null(again.Json["secret"]);
            Assert.Null(again.Json["url"]);
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.idempotency_keys WHERE result::text LIKE '%{secret}%'"));
            foreach (var name in new[] { "token", "client", "webhook" })
            {
                Assert.Equal((string?)first[name]?["id"], (string?)again.Json[name]?["id"]);
            }
            return first;
        }
        await TwiceAsync("tokens", new JsonObject { ["name"] = "Script" }, "k-token");
        await TwiceAsync("preview-tokens", new JsonObject { ["site"] = "main", ["shared"] = true }, "k-preview");
        var client = await TwiceAsync("clients", new JsonObject { ["name"] = "Pipeline", ["roles"] = new JsonArray("viewer") }, "k-client");
        await TwiceAsync($"clients/{client["client"]!["id"]}/rotate-secret", null, "k-rotate");
        await TwiceAsync("webhooks", new JsonObject { ["name"] = "Site", ["url"] = "https://www.example.com/hooks", ["events"] = new JsonArray("entry.published") }, "k-webhook");
    }

    [Fact]
    public async Task Every_result_with_a_secret_says_so()
    {
        await using var host = await Hosts.StartAsync();
        var results = host.Services.GetRequiredService<OperationCatalog>().Operations.Select(o => o.ResultType).Distinct()
            .Where(t => t.GetProperty("Secret") is not null && t != typeof(ClientView)).ToList();   // a client's view has the start of it, to tell it by
        Assert.Contains(typeof(CreatedToken), results);
        Assert.All(results, t => Assert.True(typeof(IShownOnceResult).IsAssignableFrom(t), $"{t.Name} carries a secret and is stored with it for a retry"));
    }
}
