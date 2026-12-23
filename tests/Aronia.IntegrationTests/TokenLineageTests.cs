using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Token lineage (docs/spec/09-security.md#identity): every token made with another records its creator
/// (<c>details.parent</c>), and disabling or deleting a user, recovery's "sign out everywhere else", sign-out and
/// <c>tokens.revoke</c> reach all descendants, across every token kind. Tokens outside that lineage stay live.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private sealed record MintedToken(string Name, Guid Id, string Kind, string Secret);

    private sealed class TokenFamily
    {
        public required string Csrf { get; init; }
        public required MintedToken Survivor { get; init; }
        public required List<MintedToken> PatTokens { get; init; }
        public required List<MintedToken> SessionTokens { get; init; }
        public MintedToken Pat => PatTokens[0];
        public MintedToken PatService => PatTokens.First(t => t.Name == "lin-pat-service");
        public IEnumerable<MintedToken> All => PatTokens.Concat(SessionTokens);
    }

    private static async Task<MintedToken> MintAsync(HttpClient creator, string name, JsonObject body)
    {
        body["name"] = name;
        var created = (await creator.PostJson("tokens", body)).Expect(HttpStatusCode.Created).Json;
        var token = created["token"]!;
        return new MintedToken(name, Guid.Parse((string)token["id"]!), (string)token["kind"]!, (string)created["secret"]!);
    }

    /// <summary>
    /// Tokens of every kind minted through Ola's session-bound token and through her personal access token, each branch a
    /// chain of descendants, plus a service token of the local developer's (another principal) that must stay live.
    /// </summary>
    private static async Task<TokenFamily> MintFamilyAsync(Setup setup, SignInBrowser browser)
    {
        var host = setup.Host;
        var access = host.Services.GetRequiredService<AccessOptions>();
        var pat = await host.Executor.ExecuteAsync(new CreateToken { Name = "lin-pat", Scopes = ["admin"] },
            new ExecutionOptions(Actor.ForUser("ola@example.com", access, ["*"])), Ct);
        var survivor = await host.ExecuteAsync(new CreateToken { Name = "survivor-token", Kind = "service", Scopes = ["content:read"], Roles = ["viewer"] });
        var sessionToken = await browser.SessionTokenAsync(host.Address!, Ct);
        var sessionSecret = (string)sessionToken["access_token"]!;
        using var session = host.CreateAuthoringClient(sessionSecret);
        var sessionMeta = (await session.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
        var sessionRoot = new MintedToken("lin-session-root", Guid.Parse((string)sessionMeta["actor"]!["token"]!), "oauth", sessionSecret);

        using var patClient = host.CreateAuthoringClient(pat.Secret);
        var patTokens = new List<MintedToken> { new("lin-pat", pat.Token.Id, "personal", pat.Secret!) };
        var sessionTokens = new List<MintedToken> { sessionRoot };

        // Minted with the session-bound token.
        sessionTokens.Add(await MintAsync(session, "lin-session-personal", new JsonObject { ["scopes"] = new JsonArray("admin") }));
        var sessionService = await MintAsync(session, "lin-session-service",
            new JsonObject { ["kind"] = "service", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("admin") });
        sessionTokens.Add(sessionService);
        sessionTokens.Add(await MintAsync(session, "lin-session-read", new JsonObject { ["kind"] = "read", ["site"] = "main" }));
        using (var service = host.CreateAuthoringClient(sessionService.Secret))
        {
            sessionTokens.Add(await MintAsync(service, "lin-session-service-child-read", new JsonObject { ["kind"] = "read", ["site"] = "main" }));
        }

        // Minted with the personal access token, including a chain three tokens deep.
        patTokens.Add(await MintAsync(patClient, "lin-pat-personal", new JsonObject { ["scopes"] = new JsonArray("admin") }));
        var patService = await MintAsync(patClient, "lin-pat-service",
            new JsonObject { ["kind"] = "service", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("admin") });
        patTokens.Add(patService);
        patTokens.Add(await MintAsync(patClient, "lin-pat-read", new JsonObject { ["kind"] = "read", ["site"] = "main" }));
        using (var service = host.CreateAuthoringClient(patService.Secret))
        {
            var child = await MintAsync(service, "lin-pat-service-child",
                new JsonObject { ["kind"] = "service", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("admin") });
            patTokens.Add(child);
            using var grandchildService = host.CreateAuthoringClient(child.Secret);
            patTokens.Add(await MintAsync(grandchildService, "lin-pat-service-grandchild-read", new JsonObject { ["kind"] = "read", ["site"] = "main" }));
        }

        return new TokenFamily
        {
            Csrf = (string)sessionToken["csrf"]!,
            Survivor = new MintedToken("survivor-token", survivor.Token.Id, "service", survivor.Secret!),
            PatTokens = patTokens,
            SessionTokens = sessionTokens,
        };
    }

    private static async Task<HttpStatusCode> TokenStatusAsync(Setup setup, MintedToken token)
    {
        if (token.Kind == "read")
        {
            var reply = await setup.Host.Query.GetJson("sites/main/routes", r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Secret));
            return reply.Status;
        }
        using var client = setup.Host.CreateAuthoringClient(token.Secret);
        return (await client.GetJson("meta")).Status;
    }

    private static async Task AssertLiveAsync(Setup setup, MintedToken token, bool live = true)
    {
        var status = await TokenStatusAsync(setup, token);
        if (live)
        {
            Assert.True(status == HttpStatusCode.OK, $"{token.Name} ({token.Kind}) should work, answered {(int)status}");
        }
        else
        {
            Assert.True(status == HttpStatusCode.Unauthorized, $"{token.Name} ({token.Kind}) should be refused, answered {(int)status}");
        }
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("recover")]
    public async Task Tokens_made_by_a_tokens_manage_user_are_revoked_when_their_access_ends(string action)
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "admin" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var family = await MintFamilyAsync(setup, browser);
        foreach (var token in family.All)
        {
            await AssertLiveAsync(setup, token);
        }
        await AssertLiveAsync(setup, family.Survivor);

        if (action == "disable")
        {
            (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK);
        }
        else if (action == "delete")
        {
            (await host.Authoring.PostJson("users/ola@example.com/delete")).Expect(HttpStatusCode.OK);
        }
        else
        {
            await RequestRecoveryAsync(setup, "ola@example.com");
            using var tablet = new SignInBrowser();
            await tablet.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "recovery"), revokeOthers: true, cancellationToken: Ct);
        }

        foreach (var token in family.All)
        {
            await AssertLiveAsync(setup, token, live: false);
        }
        await AssertLiveAsync(setup, family.Survivor);

        if (action == "delete")
        {
            Assert.Equal(0, await CountAsync(setup,
                "SELECT count(*) FROM aronia.api_tokens WHERE user_id = 'ola@example.com' OR name LIKE 'lin-%' OR created_by ->> 'id' = 'ola@example.com'"));
        }
        else
        {
            Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE name LIKE 'lin-%' AND revoked_at IS NULL"));
        }
    }

    [Fact]
    public async Task Revoking_a_token_revokes_its_descendants_but_not_its_creator_or_other_branches()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "admin" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var family = await MintFamilyAsync(setup, browser);
        foreach (var token in family.All)
        {
            await AssertLiveAsync(setup, token);
        }

        // Revoking the middle service token reaches its descendants only; its creator, siblings and session branch stay.
        (await host.Authoring.PostJson($"tokens/{family.PatService.Id}/revoke")).Expect(HttpStatusCode.OK);
        foreach (var name in new[] { "lin-pat-service", "lin-pat-service-child", "lin-pat-service-grandchild-read" })
        {
            await AssertLiveAsync(setup, family.PatTokens.Single(t => t.Name == name), live: false);
        }
        foreach (var token in family.PatTokens.Where(t => t != family.PatService && !t.Name.StartsWith("lin-pat-service", StringComparison.Ordinal)))
        {
            await AssertLiveAsync(setup, token);
        }
        foreach (var token in family.SessionTokens)
        {
            await AssertLiveAsync(setup, token);
        }
        await AssertLiveAsync(setup, family.Survivor);

        // Revoking the personal access token reaches the remaining branch (personal, service and read children).
        (await host.Authoring.PostJson($"tokens/{family.Pat.Id}/revoke")).Expect(HttpStatusCode.OK);
        foreach (var token in family.PatTokens)
        {
            await AssertLiveAsync(setup, token, live: false);
        }
        foreach (var token in family.SessionTokens)
        {
            await AssertLiveAsync(setup, token);
        }
        await AssertLiveAsync(setup, family.Survivor);
    }

    [Fact]
    public async Task Signing_out_expires_tokens_made_with_the_session_bound_token_but_not_other_tokens()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "admin" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var family = await MintFamilyAsync(setup, browser);
        foreach (var token in family.All)
        {
            await AssertLiveAsync(setup, token);
        }

        Assert.Equal(204, await browser.SignOutAsync(host.Address!, family.Csrf, Ct));
        foreach (var token in family.SessionTokens)
        {
            await AssertLiveAsync(setup, token, live: false);
        }
        foreach (var token in family.PatTokens)
        {
            await AssertLiveAsync(setup, token);
        }
        await AssertLiveAsync(setup, family.Survivor);
    }

    [Fact]
    public async Task A_legacy_token_without_a_parent_is_still_revoked_with_the_user_who_made_it()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "admin" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var sessionToken = await browser.SessionTokenAsync(host.Address!, Ct);
        using var session = host.CreateAuthoringClient((string)sessionToken["access_token"]!);
        var read = await MintAsync(session, "lin-legacy-read", new JsonObject { ["kind"] = "read", ["site"] = "main" });
        var service = await MintAsync(session, "lin-legacy-service",
            new JsonObject { ["kind"] = "service", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("content:read", "admin") });
        MintedToken serviceChild;
        using (var serviceClient = host.CreateAuthoringClient(service.Secret))
        {
            serviceChild = await MintAsync(serviceClient, "lin-legacy-service-child", new JsonObject { ["kind"] = "read", ["site"] = "main" });
        }
        await AssertLiveAsync(setup, read);
        await AssertLiveAsync(setup, serviceChild);

        // The shape rows made before every token recorded its creator had: no details.parent (created_by is what remains).
        await Database.ExecuteAsync(host, TestDb.Either(
            "UPDATE aronia.api_tokens SET details = details - 'parent' WHERE name IN ('lin-legacy-read', 'lin-legacy-service', 'lin-legacy-service-child')",
            "UPDATE api_tokens SET details = json_remove(details, '$.parent') WHERE name IN ('lin-legacy-read', 'lin-legacy-service', 'lin-legacy-service-child')"));
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE name LIKE 'lin-legacy%' AND details ->> 'parent' IS NOT NULL"));

        (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK);
        await AssertLiveAsync(setup, read, live: false);
        await AssertLiveAsync(setup, service, live: false);
        await AssertLiveAsync(setup, serviceChild, live: false);
    }
}
