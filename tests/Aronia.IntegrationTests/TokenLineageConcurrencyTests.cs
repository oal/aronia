using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Token creation and every revocation serialise on one transaction-scoped token lock (ADR 0022): a revoke that waits
/// for a creation in flight starts its statement on a fresh snapshot and includes the new token, and a creation that
/// waits for a revoke reads the creator afresh and is refused when it was revoked. Postgres-only (SQLite is one writer).
/// </summary>
public sealed class TokenLineageConcurrencyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static TokenRow Token(Guid id, string kind, string? userId, JsonObject details, ActorRef? createdBy = null, string? site = null) =>
        new(id, kind, Hash(id.ToString()), "tok", id.ToString(), userId, null, false, ["*"], [], site, details, Now,
            createdBy ?? new ActorRef(ActorKind.User, "kari@example.com", null), null, null, null);

    private static TokenRow Child(Guid id, TokenRow parent, string kind = "read", string? site = null) =>
        Token(id, kind, null, new JsonObject { ["parent"] = parent.Id.ToString() },
            new ActorRef(ActorKind.Service, "service:" + parent.Id, null), site);

    /// <summary>Gives a user the administrator's role: an operation goes by the rights stored, not by those of the actor it is given.</summary>
    private static async Task AdministratorAsync(AroniaTestHost host, string user) =>
        (await host.Authoring.PutJson($"users/{user}/roles", new JsonObject { ["roles"] = new JsonArray("admin") })).Expect(HttpStatusCode.OK);

    private static async Task WaitForAdvisoryWaiterAsync(AroniaTestHost host)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!await TestDb.WaitsForLockAsync(host))
        {
            Assert.True(DateTime.UtcNow < until, "nothing waited for the token lock");
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task A_revoke_holding_the_token_lock_makes_a_concurrent_CreateToken_refuse_the_revoked_creator()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        await using var host = await Hosts.StartAsync();
        var root = await host.ExecuteAsync(new CreateToken { Name = "root", Kind = "service", Scopes = ["admin", "content:read"], Roles = ["admin"] });
        using var client = host.CreateAuthoringClient(root.Secret);
        // Warm the 10-second validation cache so authentication doesn't touch the root row the revoke holds.
        (await client.GetJson("meta")).Expect(HttpStatusCode.OK);

        var storage = host.Services.GetRequiredService<IStorage>();
        await using var revoke = await storage.BeginAsync(Ct);
        await revoke.Operations.LockTokensAsync(Ct);
        await revoke.Operations.RevokeTokenAsync(root.Token.Id, host.Clock.GetUtcNow(), Ct);
        var creating = Task.Run(() => client.PostJson("tokens", new JsonObject { ["kind"] = "read", ["name"] = "child", ["site"] = "main" }), Ct);
        await WaitForAdvisoryWaiterAsync(host);
        Assert.False(creating.IsCompleted, "creation didn't wait for the token lock");
        await revoke.CommitAsync(Ct);

        var refused = await creating;
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
        Assert.Equal("tokenRevoked", (string?)refused.Json["reason"]);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'child'"));
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("session")]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("client")]
    [InlineData("site")]
    [InlineData("authorization")]
    [InlineData("all")]
    public async Task A_revocation_waits_for_a_token_creation_in_flight_and_includes_the_new_token(string what)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite is one writer.");
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        const string user = "kari@example.com";
        var rootId = Guid.Parse("01990000-0000-7000-8000-000000000101");
        var middleId = Guid.Parse("01990000-0000-7000-8000-000000000102");
        var childId = Guid.Parse("01990000-0000-7000-8000-000000000103");
        var survivorId = Guid.Parse("01990000-0000-7000-8000-000000000104");
        var authId = Guid.Parse("01990000-0000-7000-8000-000000000105");
        var sessionId = Guid.Parse("01990000-0000-7000-8000-000000000106");

        var root = what switch
        {
            "session" => Token(rootId, "oauth", user, new JsonObject { ["session"] = sessionId.ToString() }),
            "disable" or "delete" => Token(rootId, "personal", user, new JsonObject()),
            "client" => Token(rootId, "oauth", null, new JsonObject { ["clientId"] = "svc_x" }, new ActorRef(ActorKind.Service, "service:svc_x", null)),
            "site" => Token(rootId, "read", null, new JsonObject(), site: "docs"),
            "authorization" => Token(rootId, "oauth", user, new JsonObject { ["authorization"] = authId.ToString() }),
            _ => Token(rootId, "service", null, new JsonObject()),
        };
        var middle = what is "disable" or "delete" ? Child(middleId, root, "service") : null;
        var parent = middle ?? root;
        var survivor = Token(survivorId, "service", null, new JsonObject(), new ActorRef(ActorKind.User, "ola@example.com", null));

        await using (var setup = await storage.BeginAsync(Ct))
        {
            if (what is "session" or "authorization" or "disable" or "delete")
            {
                await setup.Identity.InsertUserAsync(new UserRow(user, user, "Kari", Now, Now), Ct);
            }
            if (what == "session")
            {
                await setup.Identity.InsertSessionAsync(new UserSessionRow(sessionId, user, Hash("session"), "passkey", Now, Now, Now.AddDays(1), null), Ct);
            }
            if (what == "authorization")
            {
                await setup.Identity.InsertAuthorizationAsync(new AuthorizationRow(authId, user, "client", "Client", ["content:read"], "https://cms.example.com/mcp",
                    Now, Now.AddDays(30), null, "https://cms.example.com", false), Ct);
            }
            var tokens = new List<TokenRow> { root, survivor };
            if (middle is not null)
            {
                tokens.Add(middle);
            }
            foreach (var token in tokens)
            {
                await setup.Operations.InsertTokenAsync(token, Ct);
            }
            await setup.CommitAsync(Ct);
        }

        await using var creating = await storage.BeginAsync(Ct);
        await creating.Operations.LockTokensAsync(Ct);
        Assert.NotNull(await creating.Operations.LockTokenAsync(parent.Id, Ct));
        await creating.Operations.InsertTokenAsync(Child(childId, parent, site: "main"), Ct);

        var revoking = Task.Run(async () =>
        {
            await using var session = await storage.BeginAsync(Ct);
            switch (what)
            {
                case "revoke":
                    await session.Operations.RevokeTokenAsync(rootId, Now, Ct);
                    break;
                case "session":
                    await session.Identity.EndSessionAsync(sessionId, Now, Ct);
                    break;
                case "disable":
                    await session.Identity.RevokeUserAccessAsync(user, Now, keepSession: null, Ct);
                    break;
                case "delete":
                    await session.Identity.DeleteUserAsync(user, "deleted-user:1", Ct);
                    break;
                case "client":
                    await session.Identity.RevokeClientTokensAsync("svc_x", Now, Ct);
                    break;
                case "site":
                    await session.Operations.RevokeSiteTokensAsync("docs", Now, Ct);
                    break;
                case "authorization":
                    await session.Identity.RevokeAuthorizationAsync(authId, Now, Ct);
                    break;
                case "all":
                    await session.Identity.RevokeAllCredentialsAsync(Now, survivorId, keepSession: null, Ct);
                    break;
            }
            await session.CommitAsync(Ct);
        }, Ct);
        await WaitForAdvisoryWaiterAsync(host);
        Assert.False(revoking.IsCompleted, $"{what} didn't wait for the token lock");
        await creating.CommitAsync(Ct);
        await revoking;

        await using var check = await storage.BeginReadAsync(Ct);
        var child = await check.Operations.GetTokenAsync(childId, Ct);
        if (what == "delete")
        {
            Assert.Null(child);
        }
        else if (what == "session")
        {
            Assert.NotNull(child);
            Assert.Equal(Now, child.ExpiresAt);
            Assert.Null(child.RevokedAt);
        }
        else
        {
            Assert.NotNull(child);
            Assert.NotNull(child.RevokedAt);
        }
        Assert.Null((await check.Operations.GetTokenAsync(survivorId, Ct))?.RevokedAt);
    }

    [Fact]
    public async Task A_preview_creation_that_waited_for_the_token_lock_sees_the_creator_expired_by_sign_out()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        const string user = "kari@example.com";
        var rootId = Guid.Parse("01990000-0000-7000-8000-000000000201");
        var sessionId = Guid.Parse("01990000-0000-7000-8000-000000000202");
        var rootExpires = now.AddDays(1);
        await using (var setup = await storage.BeginAsync(Ct))
        {
            await setup.Identity.InsertUserAsync(new UserRow(user, user, "Kari", now, now), Ct);
            await setup.Identity.InsertSessionAsync(new UserSessionRow(sessionId, user, Hash("session"), "passkey", now, now, rootExpires, null), Ct);
            await setup.Operations.InsertTokenAsync(Token(rootId, TokenKinds.OAuth, user, new JsonObject { ["session"] = sessionId.ToString(), ["audience"] = TokenAudiences.Authoring })
                with { ExpiresAt = rootExpires }, Ct);
            await setup.CommitAsync(Ct);
        }
        await AdministratorAsync(host, user);
        var actor = new Actor(ActorKind.User, user, "Kari", TokenAudiences.Authoring, ["*"])
        {
            Permissions = [Permissions.All],
            TokenId = rootId,
            TokenExpiresAt = rootExpires,
            SessionId = sessionId,
        };
        // Hold the token lock, let the preview creation wait on it with the operation's clock at T0, then sign the session
        // out at T1 (the creator's expiry becomes T1) before releasing the lock. The creation must re-read the clock and
        // refuse the now-expired creator; its operation time T0 is stale.
        await using var signOut = await storage.BeginAsync(Ct);
        await signOut.Operations.LockTokensAsync(Ct);
        var creating = Task.Run(() => host.Executor.ExecuteAsync(new CreatePreviewToken { Site = "main", Shared = true }, new ExecutionOptions(actor), Ct), Ct);
        await WaitForAdvisoryWaiterAsync(host);
        Assert.False(creating.IsCompleted, "preview creation didn't wait for the token lock");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await signOut.Identity.EndSessionAsync(sessionId, host.Clock.GetUtcNow(), Ct);
        await signOut.CommitAsync(Ct);

        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => creating);
        Assert.Equal(Problems.ProblemCode.Unauthenticated, refused.Problem.Code);
        Assert.Equal("tokenExpired", refused.Problem.Reason);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'Preview'"));
    }

    [Fact]
    public async Task A_service_token_descendant_created_while_sign_out_held_the_token_lock_sees_its_expired_chain()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        const string user = "kari@example.com";
        var rootId = Guid.Parse("01990000-0000-7000-8000-000000000301");
        var serviceId = Guid.Parse("01990000-0000-7000-8000-000000000302");
        var sessionId = Guid.Parse("01990000-0000-7000-8000-000000000303");
        await using (var setup = await storage.BeginAsync(Ct))
        {
            await setup.Identity.InsertUserAsync(new UserRow(user, user, "Kari", now, now), Ct);
            await setup.Identity.InsertSessionAsync(new UserSessionRow(sessionId, user, Hash("session"), "passkey", now, now, now.AddDays(1), null), Ct);
            await setup.Operations.InsertTokenAsync(Token(rootId, TokenKinds.OAuth, user, new JsonObject { ["session"] = sessionId.ToString(), ["audience"] = TokenAudiences.Authoring })
                with { ExpiresAt = now.AddDays(1) }, Ct);
            await setup.Operations.InsertTokenAsync(Token(serviceId, TokenKinds.Service, null, new JsonObject { ["parent"] = rootId.ToString() },
                new ActorRef(ActorKind.Service, "service:" + rootId, null)) with { Roles = ["admin"] }, Ct);
            await setup.CommitAsync(Ct);
        }
        await AdministratorAsync(host, user);
        var actor = new Actor(ActorKind.Service, "service:" + serviceId, "child", TokenAudiences.Authoring, ["*"])
        {
            Permissions = [Permissions.All],
            TokenId = serviceId,
        };
        await using var signOut = await storage.BeginAsync(Ct);
        await signOut.Operations.LockTokensAsync(Ct);
        var creating = Task.Run(() => host.Executor.ExecuteAsync(new CreateToken { Kind = "read", Name = "grandchild", Site = "main" },
            new ExecutionOptions(actor), Ct), Ct);
        await WaitForAdvisoryWaiterAsync(host);
        Assert.False(creating.IsCompleted, "token creation didn't wait for the token lock");
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await signOut.Identity.EndSessionAsync(sessionId, host.Clock.GetUtcNow(), Ct);
        await signOut.CommitAsync(Ct);

        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => creating);
        Assert.Equal(Problems.ProblemCode.Unauthenticated, refused.Problem.Code);
        Assert.Equal("tokenExpired", refused.Problem.Reason);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'grandchild'"));
    }

    [Fact]
    public async Task A_creation_that_waited_for_the_token_lock_sees_its_connection_expired_meanwhile()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres advisory lock concurrency; SQLite has one writer.");
        await using var host = await Hosts.StartAsync();
        var storage = host.Services.GetRequiredService<IStorage>();
        var now = host.Clock.GetUtcNow();
        const string user = "kari@example.com";
        var rootId = Guid.Parse("01990000-0000-7000-8000-000000000401");
        var authorizationId = Guid.Parse("01990000-0000-7000-8000-000000000402");
        await using (var setup = await storage.BeginAsync(Ct))
        {
            await setup.Identity.InsertUserAsync(new UserRow(user, user, "Kari", now, now), Ct);
            await setup.Identity.InsertAuthorizationAsync(new AuthorizationRow(authorizationId, user, "https://cms.example.com/client.json", "Client", ["*"],
                TokenAudiences.Authoring, now, now.AddMinutes(30), null, "https://cms.example.com", false), Ct);
            await setup.Operations.InsertTokenAsync(Token(rootId, TokenKinds.OAuth, user,
                new JsonObject { ["authorization"] = authorizationId.ToString(), ["audience"] = TokenAudiences.Authoring }) with { ExpiresAt = now.AddDays(1) }, Ct);
            await setup.CommitAsync(Ct);
        }
        await AdministratorAsync(host, user);
        var actor = new Actor(ActorKind.User, user, "Kari", "Client", ["*"])
        {
            Permissions = [Permissions.All],
            TokenId = rootId,
            TokenExpiresAt = now.AddDays(1),
        };
        await using var held = await storage.BeginAsync(Ct);
        await held.Operations.LockTokensAsync(Ct);
        var creating = Task.Run(() => host.Executor.ExecuteAsync(new CreateToken { Kind = "read", Name = "bound-child", Site = "main" },
            new ExecutionOptions(actor), Ct), Ct);
        await WaitForAdvisoryWaiterAsync(host);
        Assert.False(creating.IsCompleted, "token creation didn't wait for the token lock");
        host.Clock.Advance(TimeSpan.FromHours(1));
        await held.CommitAsync(Ct);

        var refused = await Assert.ThrowsAsync<Problems.ProblemException>(() => creating);
        Assert.Equal(Problems.ProblemCode.Unauthenticated, refused.Problem.Code);
        Assert.Equal("tokenRevoked", refused.Problem.Reason);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE name = 'bound-child'"));
    }
}
