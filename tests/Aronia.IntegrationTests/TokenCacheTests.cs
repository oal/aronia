using System.Net;
using Example.Model;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Tokens;
using Aronia.Operations.Users;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The authenticator's cache of validated tokens (docs/spec/09-security.md#identity): it holds so many and no more, a token or a
/// user's access is trusted for its lifetime only, whoever asked about the token meanwhile, and leaving the cache changes no answer.
/// </summary>
public sealed class TokenCacheTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> Grants = new() { ["Aronia:Access:Grants:ed@example.com:Roles:0"] = "editor" };

    [Fact]
    public async Task The_cache_holds_no_more_than_its_capacity_and_answers_the_same()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>(), configuration: Grants);
        var secrets = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            secrets.Add(await host.Services.IssueUserTokenAsync("ed@example.com", $"token {i}", ["content:read"], Ct));
        }
        var tokens = new TokenAuthenticator(host.Services.GetRequiredService<IStorage>(), host.Services.GetRequiredService<AccessOptions>(), host.Clock,
            host.Services.GetRequiredService<HostInfo>()) { Capacity = 5 };
        async Task<string?> ReasonAsync(string secret) =>
            (await Assert.ThrowsAsync<ProblemException>(async () => await tokens.AuthenticateAsync(secret, Ct))).Problem.Reason;

        foreach (var secret in secrets)
        {
            Assert.Equal("ed@example.com", (await tokens.AuthenticateAsync(secret, Ct)).Id);
            Assert.InRange(tokens.Held, 1, 5);
            // Asking about it as the rate limits do is held to the same.
            host.Clock.Advance(TokenAuthenticator.CacheLifetime);
            Assert.NotNull(await tokens.IdentifyAsync(secret, Ct));
            Assert.InRange(tokens.Held, 1, 5);
        }

        // Revoked: refused whether it was held or not, and again once others took its place.
        var revoked = (await tokens.AuthenticateAsync(secrets[0], Ct)).TokenId!.Value;
        await host.ExecuteAsync(new RevokeToken { Token = revoked });
        tokens.Forget(OperationExecutor.HashToken(secrets[0]));
        Assert.Equal("tokenRevoked", await ReasonAsync(secrets[0]));
        foreach (var secret in secrets.Skip(1))
        {
            await tokens.AuthenticateAsync(secret, Ct);
        }
        Assert.Equal("tokenRevoked", await ReasonAsync(secrets[0]));
        // One that no token has is never held.
        tokens.ForgetUser("ed@example.com");
        Assert.Equal(0, tokens.Held);
        Assert.Equal("invalidToken", await ReasonAsync("aru_nobodys"));
        Assert.Equal(0, tokens.Held);
    }

    [Fact]
    public async Task A_users_access_is_read_again_after_its_lifetime_though_the_rate_limits_looked_the_token_up_first()
    {
        await using var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddIdentity(),
            configuration: new Dictionary<string, string?> { ["Aronia:RateLimits:Enabled"] = "true", ["Aronia:Identity:Issuer"] = "https://cms.example.com" });
        await host.ExecuteAsync(new InviteUser { Email = "vic@example.com", Roles = ["editor"] });
        var secret = (await host.Executor.ExecuteAsync(new CreateToken { Name = "vic" },
            new ExecutionOptions(Actor.ForUser("vic@example.com", host.Services.GetRequiredService<AccessOptions>(), ["*"]) with { Permissions = Actor.LocalDeveloperPermissions }), Ct)).Secret!;
        // Another host of the same site, asked from a network that is limited.
        await using var other = await host.StartReplicaAsync();
        other.RemoteAddress = IPAddress.Parse("203.0.113.7");
        using var vic = other.CreateAuthoringClient(secret);
        (await vic.GetJson("entries?limit=1")).Expect(HttpStatusCode.OK);

        await host.ExecuteAsync(new SetUserRoles { User = "vic@example.com", Roles = [] });
        host.Clock.Advance(TokenAuthenticator.CacheLifetime);
        Assert.Equal("missingPermission", (string?)(await vic.GetJson("entries?limit=1")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
    }
}
