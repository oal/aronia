using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M8-A2 verification's fixes (M8-B1): a deletion excludes the user's own writes in flight, a user's token never
/// works for a later user with the same id, a provider's trusted email links only where the provider is trusted to
/// (<c>LinkByEmail</c>), and acting on another user's tokens or invitation needs every permission they hold.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static Task<long> CountAsync(Setup setup, string sql) => Database.ScalarAsync(setup.Host, sql);

    private static async Task<string> TokenForAsync(Setup setup, string user, IReadOnlyList<string>? scopes = null)
    {
        var access = setup.Host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var created = await setup.Host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = user + "'s laptop", Scopes = scopes },
            new Operations.ExecutionOptions(Operations.Actor.ForUser(user, access, ["*"])), Ct);
        return created.Secret!;
    }

    [Fact]
    public async Task Deleting_a_user_excludes_their_own_writes_in_flight_so_nothing_they_make_outlives_it()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:minter:0"] = "tokens.manage",
            ["Aronia:Access:Roles:minter:1"] = "content.read",
            ["Aronia:Access:Grants:vic@example.com:Roles:0"] = "minter",
        });
        var host = setup.Host;
        await InviteAsync(setup, "vic@example.com", "Vic");
        var secret = await TokenForAsync(setup, "vic@example.com");
        using var vic = host.CreateAuthoringClient(secret);
        (await vic.GetJson("meta")).Expect(HttpStatusCode.OK);

        // Four workers create tokens with Vic's token as fast as they can while Vic is deleted.
        var made = new ConcurrentBag<string>();
        using var stop = new CancellationTokenSource();
        var refusedAfter = 0;
        async Task WorkAsync(int worker)
        {
            using var client = host.CreateAuthoringClient(secret);
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                var response = await client.PostJson("tokens", new JsonObject { ["name"] = $"worker {worker} #{i}" });
                if (response.Status == HttpStatusCode.Created)
                {
                    made.Add((string)response.Json["secret"]!);
                }
                else
                {
                    Assert.Equal(HttpStatusCode.Unauthorized, response.Status);
                    Interlocked.Increment(ref refusedAfter);
                }
            }
        }
        var workers = Enumerable.Range(0, 4).Select(w => Task.Run(() => WorkAsync(w), Ct)).ToList();
        while (made.Count < 8)
        {
            await Task.Delay(10, Ct);
        }
        (await host.Authoring.PostJson("users/vic@example.com/delete")).Expect(HttpStatusCode.OK);
        await Task.Delay(300, Ct);
        await stop.CancelAsync();
        await Task.WhenAll(workers);

        Assert.True(refusedAfter > 0, "no worker wrote after the deletion");
        // Nothing Vic made is left, under their id or otherwise, and no event names them, before or after user.deleted.
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.api_tokens WHERE user_id = 'vic@example.com' OR name LIKE 'worker %'"));
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.events WHERE actor::text LIKE '%vic@example.com%' OR payload::text LIKE '%vic@example.com%'"));
        foreach (var token in made.Append(secret))
        {
            using var client = host.CreateAuthoringClient(token);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetJson("meta")).Status);
        }
    }

    [Fact]
    public async Task Deleting_a_user_pseudonymizes_the_clients_they_registered_and_leaves_others()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:registrar:0"] = "tokens.manage",
            ["Aronia:Access:Roles:registrar:1"] = "content.read",
            ["Aronia:Access:Grants:vic@example.com:Roles:0"] = "registrar",
            ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "registrar",
        });
        var host = setup.Host;
        await InviteAsync(setup, "vic@example.com", "Vic");
        await InviteAsync(setup, "ola@example.com", "Ola");
        using var vic = host.CreateAuthoringClient(await TokenForAsync(setup, "vic@example.com", ["content:read", "admin"]));
        using var ola = host.CreateAuthoringClient(await TokenForAsync(setup, "ola@example.com", ["content:read", "admin"]));
        var pipeline = new JsonObject { ["name"] = "Pipeline", ["roles"] = new JsonArray("registrar") };
        var vicClient = (string)(await vic.PostJson("clients", pipeline)).Expect(HttpStatusCode.Created).Json["client"]!["id"]!;
        var olaClient = (string)(await ola.PostJson("clients", pipeline)).Expect(HttpStatusCode.Created).Json["client"]!["id"]!;
        var olaBefore = await Database.ScalarTextAsync(host, "SELECT created_by::text FROM aronia.clients WHERE id = $1", olaClient);
        Assert.NotNull(olaBefore);

        (await host.Authoring.PostJson("users/vic@example.com/delete")).Expect(HttpStatusCode.OK);

        var vicAfter = (await Database.ScalarTextAsync(host, "SELECT created_by::text FROM aronia.clients WHERE id = $1", vicClient))!;
        Assert.StartsWith("deleted-user:", (string?)JsonNode.Parse(vicAfter)!["id"], StringComparison.Ordinal);
        Assert.DoesNotContain("vic@example.com", vicAfter, StringComparison.Ordinal);
        Assert.Equal(olaBefore, await Database.ScalarTextAsync(host, "SELECT created_by::text FROM aronia.clients WHERE id = $1", olaClient));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.clients WHERE created_by::text LIKE '%vic@example.com%'"));
    }

    [Fact]
    public async Task A_users_token_never_works_for_a_later_user_with_the_same_id()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:vic@example.com:Roles:0"] = "editor" });
        var host = setup.Host;
        await InviteAsync(setup, "vic@example.com", "Vic");
        var secret = await TokenForAsync(setup, "vic@example.com");
        using var vic = host.CreateAuthoringClient(secret);
        (await vic.GetJson("meta")).Expect(HttpStatusCode.OK);

        // A token left behind (as a race once left them) by a user removed without it...
        await Database.ExecuteAsync(host, "DELETE FROM aronia.users WHERE id = 'vic@example.com'");
        // ...doesn't sign in as the person invited again with that address (and their roles).
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await InviteAsync(setup, "vic@example.com", "Another Vic");
        host.Services.GetRequiredService<Operations.Tokens.TokenAuthenticator>().ForgetUser("vic@example.com");
        var refused = (await vic.GetJson("meta")).Expect(HttpStatusCode.Unauthorized).Json;
        Assert.Equal("tokenRevoked", (string?)refused["reason"]);
        // The new user's own tokens work.
        using var again = host.CreateAuthoringClient(await TokenForAsync(setup, "vic@example.com"));
        (await again.GetJson("meta")).Expect(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_providers_trusted_email_signs_in_a_user_who_signs_in_another_way_only_with_link_by_email(bool linkByEmail)
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var partners = await FakeOidcProvider.StartAsync();
        var extra = new Dictionary<string, string?>();
        foreach (var (name, provider) in new[] { ("corp", corp), ("partners", partners) })
        {
            foreach (var (key, value) in provider.ProviderConfiguration(name))
            {
                extra[key] = value;
            }
        }
        extra["Aronia:Identity:Providers:corp:LinkByEmail"] = linkByEmail ? "true" : "false";
        await using var setup = await StartAsync(extra: extra);
        corp.Now = partners.Now = () => setup.Host.Clock.GetUtcNow();
        var host = setup.Host;

        async Task<SignInBrowserException?> SignInThroughAsync(string provider)
        {
            using var browser = new SignInBrowser();
            var (url, _, _) = AuthorizeUrl(setup);
            await browser.FollowAsync(url, cancellationToken: Ct);
            try
            {
                await browser.SignInAsync(provider, cancellationToken: Ct);
                return null;
            }
            catch (SignInBrowserException ex)
            {
                return ex;
            }
        }

        // Ola secured her account with a passkey; Pat signs in through partners only (provisioned there, verified email).
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using (var browser = new SignInBrowser())
        {
            await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        }
        partners.User = new FakeOidcUser("pat-1", "pat@example.com", "Pat");
        Assert.Null(await SignInThroughAsync("partners"));
        // Nina was invited and hasn't joined: she has no way to sign in yet, so a verified email finds her either way.
        await InviteAsync(setup, "nina@example.com", "Nina", "author");

        foreach (var (address, name) in new[] { ("ola@example.com", "Ola"), ("pat@example.com", "Pat") })
        {
            corp.User = new FakeOidcUser("corp-" + name, address, "Mallory");
            var refused = await SignInThroughAsync("corp");
            var user = (await host.Authoring.GetJson($"users/{address}")).Expect(HttpStatusCode.OK).Json;
            if (linkByEmail)
            {
                Assert.Null(refused);
                Assert.Contains(corp.Authority, user["signIn"]!["providers"]!.AsArray().Select(p => (string?)p));
            }
            else
            {
                // Refused without saying how the account signs in, and the account is untouched: no link, no new name.
                Assert.Equal(403, refused?.Status);
                Assert.Contains("Sign in the usual way", refused!.Body, StringComparison.Ordinal);
                Assert.DoesNotContain("passkey", refused.Body, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(corp.Authority, user["signIn"]!["providers"]!.AsArray().Select(p => (string?)p));
                Assert.Equal(name, (string?)user["name"]);
            }
        }

        corp.User = new FakeOidcUser("corp-nina", "nina@example.com", "Nina N.");
        Assert.Null(await SignInThroughAsync("corp"));
        var nina = (await host.Authoring.GetJson("users/nina@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)nina["state"]);
        Assert.Equal(corp.Authority, (string?)Assert.Single(nina["signIn"]!["providers"]!.AsArray()));
    }

    [Fact]
    public async Task Revoking_another_users_token_or_inviting_them_again_needs_every_permission_they_hold()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:keeper:0"] = "tokens.manage",
            ["Aronia:Access:Roles:keeper:1"] = "users.manage",
            ["Aronia:Access:Roles:keeper:2"] = "content.read",
            ["Aronia:Access:Grants:keeper@example.com:Roles:0"] = "keeper",
            ["Aronia:Access:Grants:boss@example.com:Roles:0"] = "admin",
            ["Aronia:Access:Grants:reader@example.com:Roles:0"] = "viewer",
        });
        var host = setup.Host;
        using var keeper = host.CreateAuthoringClient(await TokenForAsync(setup, "keeper@example.com", ["content:read", "admin"]));
        var bossToken = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "boss" },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("boss@example.com", host.Services.GetRequiredService<Operations.Access.AccessOptions>(), ["*"])), Ct);
        var readerToken = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "reader" },
            new Operations.ExecutionOptions(Operations.Actor.ForUser("reader@example.com", host.Services.GetRequiredService<Operations.Access.AccessOptions>(), ["*"])), Ct);

        // An administrator's token: beyond the keeper (dry run included). A viewer's: within.
        foreach (var path in new[] { $"tokens/{bossToken.Token.Id}/revoke?dryRun=true", $"tokens/{bossToken.Token.Id}/revoke" })
        {
            Assert.Equal("missingPermission", (string?)(await keeper.PostJson(path)).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        }
        (await keeper.PostJson($"tokens/{readerToken.Token.Id}/revoke")).Expect(HttpStatusCode.OK);

        // Inviting an invited administrator again (a new name, inviter and link) is acting on their access too.
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "boss@example.com", ["name"] = "Boss" })).Expect(HttpStatusCode.Created);
        foreach (var path in new[] { "users?dryRun=true", "users" })
        {
            Assert.Equal("missingPermission", (string?)(await keeper.PostJson(path, new JsonObject { ["email"] = "boss@example.com", ["name"] = "Not the boss" }))
                .Expect(HttpStatusCode.Forbidden).Json["reason"]);
        }
        Assert.Equal("Boss", (string?)(await host.Authoring.GetJson("users/boss@example.com")).Json["name"]);
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "reader@example.com" })).Expect(HttpStatusCode.Created);
        (await keeper.PostJson("users", new JsonObject { ["email"] = "reader@example.com", ["name"] = "Reader" })).Expect(HttpStatusCode.Created);
    }
}
