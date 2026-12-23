using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Tokens;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Roles mapped from an identity provider's groups count for connections, personal tokens and later work for a time after the
/// person's last sign-in through it (docs/spec/09-security.md#mapped-roles-and-connections).
/// </summary>
public sealed partial class RemoteMcpTests
{
    private const string Nina = "nina@corp.example.com";

    private static Dictionary<string, string?> MappedRoles(FakeOidcProvider corp, params (string Key, string? Value)[] more)
    {
        var extra = new Dictionary<string, string?>(corp.ProviderConfiguration("corp"))
        {
            ["Aronia:Identity:Providers:corp:DisplayName"] = "Corp SSO",
            ["Aronia:Identity:Providers:corp:RoleClaim"] = "groups",
            ["Aronia:Identity:Providers:corp:RoleMappings:cms-editors:0"] = "editor",
        };
        foreach (var (key, value) in more)
        {
            extra[key] = value;
        }
        corp.User = new FakeOidcUser("nina-77", Nina, "Nina") { Claims = new JsonObject { ["groups"] = new JsonArray("cms-editors") } };
        return extra;
    }

    /// <summary>A personal token of Nina's, for everything her roles give.</summary>
    private static async Task<string> NinasTokenAsync(Setup setup)
    {
        var access = setup.Host.Services.GetRequiredService<AccessOptions>();
        await using var read = await setup.Host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var nina = Actor.ForUser(Nina, access, ["*"]).WithGrants((await AccessGrants.LoadAsync(read.Identity, access, Nina, null, Ct)).Grants, access);
        return (await setup.Host.Executor.ExecuteAsync(new CreateToken { Name = "Laptop" }, new ExecutionOptions(nina), Ct)).Secret!;
    }

    /// <summary>Nina signs in on the host's pages through the provider with its second factor, in a browser of her own.</summary>
    private static async Task<SignInBrowser> NinaSignsInAsync(Setup setup, FakeOidcProvider corp)
    {
        corp.User = corp.User with
        {
            Claims = new JsonObject { ["groups"] = new JsonArray("cms-editors"), ["amr"] = new JsonArray("pwd", "mfa"), ["auth_time"] = setup.Host.Clock.GetUtcNow().ToUnixTimeSeconds() },
        };
        var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(setup.Host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
        await browser.SignInAsync("corp", new Uri(setup.Host.Address!, "/admin/"), Ct);
        return browser;
    }

    private static async Task<JsonObject> NinaConnectsAsync(Setup setup, string scope)
    {
        using var browser = new SignInBrowser();
        var (url, verifier, _) = AuthorizeUrl(setup, scope);
        var back = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), provider: "corp", cancellationToken: Ct);
        var (status, tokens) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, tokens.ToJsonString());
        return tokens;
    }

    private static async Task<JsonObject> RefreshedAsync(Setup setup, JsonObject tokens)
    {
        var (status, refreshed) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.True(status == HttpStatusCode.OK, refreshed.ToJsonString());
        return refreshed;
    }

    [Fact]
    public async Task Mapped_roles_stop_counting_for_connections_and_personal_tokens_until_the_next_sign_in_through_the_provider()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp));
        var host = setup.Host;
        var tokens = await NinaConnectsAsync(setup, "content:read content:write");
        using var laptop = host.CreateAuthoringClient(await NinasTokenAsync(setup));
        (await laptop.GetJson("sites")).Expect(HttpStatusCode.OK);

        host.Clock.Advance(TimeSpan.FromDays(6));
        (await laptop.GetJson("sites")).Expect(HttpStatusCode.OK);
        tokens = await RefreshedAsync(setup, tokens);

        host.Clock.Advance(TimeSpan.FromDays(1));
        var refused = (await laptop.GetJson("sites")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        Assert.Contains("Corp SSO", (string?)refused["hint"], StringComparison.Ordinal);
        Assert.Contains("/auth/signin", (string?)refused["hint"], StringComparison.Ordinal);
        // The connection lives on: it refreshes, and says what to do.
        tokens = await RefreshedAsync(setup, tokens);
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            Assert.Contains("Corp SSO", claude.ServerInstructions, StringComparison.Ordinal);
            var me = Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct));
            Assert.Empty(me["permissions"]!.AsArray());
            Assert.Equal("Corp SSO", (string?)me["signInAgain"]![0]!["provider"]);
            var tool = await claude.CallToolAsync("find_entries", new Dictionary<string, object?>(), cancellationToken: Ct);
            Assert.True(tool.IsError);
            Assert.Contains("\"reason\":\"providerSignInRequired\"", tool.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text, StringComparison.Ordinal);
        }

        // She signs in again: the same token and connection work at once.
        using var browser = await NinaSignsInAsync(setup, corp);
        (await laptop.GetJson("sites")).Expect(HttpStatusCode.OK);
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            Assert.NotEqual(true, (await claude.CallToolAsync("find_entries", new Dictionary<string, object?>(), cancellationToken: Ct)).IsError);
        }
        using var page = await SessionClientAsync(setup, browser);
        var roles = Assert.Single((await page.GetJson("access")).Expect(HttpStatusCode.OK).Json["providerRoles"]!.AsArray())!;
        Assert.Equal("Corp SSO", (string?)roles["provider"]);
        Assert.Equal("editor", (string?)Assert.Single(roles["roles"]!.AsArray()));
        Assert.False((bool)roles["lapsed"]!);
        Assert.Equal(host.Clock.GetUtcNow().AddDays(7), (DateTimeOffset)roles["countsUntil"]!, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_session_on_the_hosts_pages_and_roles_given_here_are_not_affected()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:Providers:corp:RoleMappings:cms-editors:1", "admin")));
        var host = setup.Host;
        using (var first = await NinaSignsInAsync(setup, corp))
        {
            using var page = await SessionClientAsync(setup, first);
            using var key = new SoftwarePasskey();
            await AddPasskeyAsync(setup, page, key, "Phone");
            host.Clock.Advance(TimeSpan.FromDays(8));
            // Signed in with a passkey, so the provider hasn't been asked: the session has her roles, a token made in it hasn't.
            using var later = await SignedInWithAsync(setup, key);
            using var session = await SessionClientAsync(setup, later);
            (await session.GetJson("entries")).Expect(HttpStatusCode.OK);
            Assert.True((bool)(await session.GetJson("access")).Expect(HttpStatusCode.OK).Json["providerRoles"]![0]!["lapsed"]!);
            var made = (string)(await session.PostJson("tokens", new JsonObject { ["name"] = "Script", ["scopes"] = new JsonArray("content:read") })).Expect(HttpStatusCode.Created).Json["secret"]!;
            using var script = host.CreateAuthoringClient(made);
            (await script.GetJson("sites")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
            // A connection approved now is made, and the page says why it can't use the roles yet.
            var (url, _, _) = AuthorizeUrl(setup);
            await later.FollowAsync(url, cancellationToken: Ct);
            await later.SignInAsync(null, cancellationToken: Ct);
            Assert.Contains("data-sign-in-again", later.Html, StringComparison.Ordinal);
            Assert.Contains("value=\"content:write\"", later.Html, StringComparison.Ordinal);
        }

        // A viewer here, whatever the provider last said: reading works, and what only the mapped role gives says why not.
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        using var laptop = host.CreateAuthoringClient(await NinasTokenAsync(setup));
        (await laptop.GetJson("sites")).Expect(HttpStatusCode.OK);
        (await laptop.PostJson("entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Ada" } }))
            .Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
    }

    [Fact]
    public async Task The_limit_can_be_changed_and_turned_off()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using (var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:MappedRolesMaxAge", "0"))))
        {
            using var browser = await NinaSignsInAsync(setup, corp);
            using var laptop = setup.Host.CreateAuthoringClient(await NinasTokenAsync(setup));
            setup.Host.Clock.Advance(TimeSpan.FromDays(60));
            Assert.Null((await laptop.GetJson("access")).Expect(HttpStatusCode.OK).Json["providerRoles"]);
        }
        await using (var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:MappedRolesMaxAge", "1.00:00:00"))))
        {
            using var browser = await NinaSignsInAsync(setup, corp);
            using var laptop = setup.Host.CreateAuthoringClient(await NinasTokenAsync(setup));
            setup.Host.Clock.Advance(TimeSpan.FromDays(1));
            (await laptop.GetJson("access")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_changeset_scheduled_past_the_limit_publishes_only_if_its_scheduler_signed_in_again(bool signsInAgain)
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp));
        var host = setup.Host;
        using var browser = await NinaSignsInAsync(setup, corp);
        using var nina = await SessionClientAsync(setup, browser);
        var (changeset, hash) = await DraftChangesetAsync(nina);
        JsonObject At(TimeSpan later) => new() { ["publishAt"] = (host.Clock.GetUtcNow() + later).ToString("O"), ["contentHash"] = hash };

        // Soon is fine; ten days ahead warns, in the dry run already.
        Assert.DoesNotContain("providerRolesLapse", (await nina.PostJson($"changesets/{changeset}/schedule?dryRun=true", At(TimeSpan.FromDays(2)))).Expect(HttpStatusCode.OK).Json.ToJsonString(), StringComparison.Ordinal);
        var scheduled = (await nina.PostConfirmed($"changesets/{changeset}/schedule", At(TimeSpan.FromDays(10)))).Expect(HttpStatusCode.OK).Json;
        var warning = Assert.Single(scheduled["warnings"]!.AsArray())!;
        Assert.Equal("providerRolesLapse", (string?)warning["code"]);
        Assert.Contains("Corp SSO", (string?)warning["message"], StringComparison.Ordinal);

        host.Clock.Advance(TimeSpan.FromDays(9));
        if (signsInAgain)
        {
            using var again = await NinaSignsInAsync(setup, corp);
        }
        host.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        await host.Services.GetRequiredService<ScheduledPublisher>().RunDueAsync(Ct);
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        if (signsInAgain)
        {
            Assert.Equal("published", (string?)view["state"]);
            return;
        }
        Assert.Equal("failed", (string?)view["state"]);
        Assert.Equal("providerSignInRequired", (string?)view["failure"]!["reason"]);
        Assert.Contains("Corp SSO", (string?)view["failure"]!["hint"], StringComparison.Ordinal);
        Assert.Single(view["entries"]!.AsArray());
    }

    [Fact]
    public async Task An_approval_counts_while_its_approvers_mapped_role_does()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Approvals:Required", "true")));
        var host = setup.Host;
        using var browser = await NinaSignsInAsync(setup, corp);
        var (changeset, _) = await ApprovedChangesetAsync(setup, browser);

        host.Clock.Advance(TimeSpan.FromDays(8));
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        // The approval wasn't taken away: it counts again once she has signed in.
        using var again = await NinaSignsInAsync(setup, corp);
        (await host.Authoring.PostConfirmed($"changesets/{changeset}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
    }
}
