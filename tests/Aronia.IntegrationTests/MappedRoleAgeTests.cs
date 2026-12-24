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
/// Roles mapped from an identity provider's groups count for a time after the person's last sign-in through it, and in the session that
/// sign-in started (docs/spec/09-security.md#mapped-roles-and-connections).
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
    public async Task A_session_started_another_way_goes_by_the_last_sign_in_through_the_provider()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:Providers:corp:RoleMappings:cms-editors:1", "admin")));
        var host = setup.Host;
        using var key = new SoftwarePasskey();
        using (var first = await NinaSignsInAsync(setup, corp))
        {
            using var page = await SessionClientAsync(setup, first);
            await AddPasskeyAsync(setup, page, key, "Phone");
        }
        // Signing in with the passkey every day confirms nothing at the provider.
        using var later = new SignInBrowser(key);
        async Task DayAsync()
        {
            host.Clock.Advance(TimeSpan.FromDays(1));
            await later.FollowAsync(new Uri(host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
            await later.SignInAsync(null, new Uri(host.Address!, "/admin/"), Ct);
        }
        var script = await NinasTokenAsync(setup);
        for (var day = 1; day <= 6; day++)
        {
            await DayAsync();
            using var page = await SessionClientAsync(setup, later);
            (await page.GetJson("entries")).Expect(HttpStatusCode.OK);
        }
        await DayAsync();
        using (var page = await SessionClientAsync(setup, later))
        {
            var refused = (await page.GetJson("access")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
            Assert.Contains("Corp SSO", (string?)refused["hint"], StringComparison.Ordinal);
            Assert.Equal("Corp SSO", (string?)refused["provider"]);
            // Nor does a write with a body that arrives later, or what gives roles.
            page.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
            (await page.PostJson("entries", Entries.Author("Ada"))).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
            (await page.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("admin") })).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        }
        using (var laptop = host.CreateAuthoringClient(script))
        {
            (await laptop.GetJson("sites")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        }
        // A connection approved now is made, and the page says why it can't use the roles yet.
        var (url, _, _) = AuthorizeUrl(setup);
        await later.FollowAsync(url, cancellationToken: Ct);
        await later.SignInAsync(null, cancellationToken: Ct);
        Assert.Contains("data-sign-in-again", later.Html, StringComparison.Ordinal);
        Assert.Contains("value=\"content:write\"", later.Html, StringComparison.Ordinal);

        // A viewer here, whatever the provider last said: reading works, and what only the mapped role gives says why not.
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        using (var page = await SessionClientAsync(setup, later))
        {
            var access = (await page.GetJson("access")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("Corp SSO", (string?)Assert.Single(access["signInAgain"]!.AsArray())!["provider"]);
            Assert.True((bool)access["providerRoles"]![0]!["lapsed"]!);
            Assert.DoesNotContain("content.write", access["permissions"]!.ToJsonString(), StringComparison.Ordinal);
        }
        // She signs in through the provider, and the passkey session has them again as well.
        using var again = await NinaSignsInAsync(setup, corp);
        using (var page = await SessionClientAsync(setup, later))
        {
            var access = (await page.GetJson("access")).Expect(HttpStatusCode.OK).Json;
            Assert.Null(access["signInAgain"]);
            Assert.Contains("content.write", access["permissions"]!.ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_session_started_through_the_provider_keeps_its_roles_while_it_lives_and_so_does_what_was_approved_in_it()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:MappedRolesMaxAge", "01:00:00"), ("Aronia:Approvals:Required", "true")));
        var host = setup.Host;
        using var key = new SoftwarePasskey();
        using var through = await NinaSignsInAsync(setup, corp);
        using (var page = await SessionClientAsync(setup, through))
        {
            await AddPasskeyAsync(setup, page, key, "Phone");
        }
        using var passkey = await SignedInWithAsync(setup, key);
        var (kept, _) = await ApprovedChangesetAsync(setup, through);
        var (other, _) = await ApprovedChangesetAsync(setup, passkey);
        var (late, _) = await ApprovedChangesetAsync(setup, through);

        host.Clock.Advance(TimeSpan.FromHours(2));
        using (var page = await SessionClientAsync(setup, through))
        {
            (await page.GetJson("entries")).Expect(HttpStatusCode.OK);
            Assert.Null((await page.GetJson("access")).Expect(HttpStatusCode.OK).Json["signInAgain"]);
        }
        using (var page = await SessionClientAsync(setup, passkey))
        {
            (await page.GetJson("entries")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        }
        (await host.Authoring.PostConfirmed($"changesets/{kept}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{other}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        // Stepping up at the provider reads no groups, so it is no sign-in through it.
        await Database.ExecuteAsync(host, "UPDATE aronia.user_sessions SET step_up_method = 'oidc:corp' WHERE method = 'passkey'");
        using (var page = await SessionClientAsync(setup, passkey))
        {
            (await page.GetJson("entries")).Problem(HttpStatusCode.Forbidden, "refused", "providerSignInRequired");
        }
        // Once the session is over, its approval goes by the last sign-in as everything else.
        host.Clock.Advance(TimeSpan.FromHours(11));
        (await host.Authoring.PostJson($"changesets/{late}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task Nothing_asks_to_sign_in_again_for_a_role_that_is_given_here_too()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp));
        var host = setup.Host;
        using var key = new SoftwarePasskey();
        using (var first = await NinaSignsInAsync(setup, corp))
        {
            using var page = await SessionClientAsync(setup, first);
            await AddPasskeyAsync(setup, page, key, "Phone");
        }
        var tokens = await NinaConnectsAsync(setup, "content:read content:write");
        // An administrator here has all an editor has.
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("admin") })).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(8));
        tokens = await RefreshedAsync(setup, tokens);
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            Assert.DoesNotContain("Corp SSO", claude.ServerInstructions, StringComparison.Ordinal);
            Assert.Null(Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct))["signInAgain"]);
        }
        using var later = await SignedInWithAsync(setup, key);
        using var session = await SessionClientAsync(setup, later);
        var access = (await session.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(access["signInAgain"]);
        Assert.Null(access["providerRoles"]);
        var (url, _, _) = AuthorizeUrl(setup);
        await later.FollowAsync(url, cancellationToken: Ct);
        await later.SignInAsync(null, cancellationToken: Ct);
        Assert.DoesNotContain("data-sign-in-again", later.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_asks_to_sign_in_again_for_a_role_the_tokens_scopes_leave_nothing_more_of()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp));
        var host = setup.Host;
        using var key = new SoftwarePasskey();
        using (var first = await NinaSignsInAsync(setup, corp))
        {
            using var page = await SessionClientAsync(setup, first);
            await AddPasskeyAsync(setup, page, key, "Phone");
        }
        // What an editor may do besides a viewer, content:read leaves nothing of.
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        var reads = await NinaConnectsAsync(setup, "content:read");
        var writes = await NinaConnectsAsync(setup, "content:read content:write");
        host.Clock.Advance(TimeSpan.FromDays(8));
        foreach (var (connection, asks) in new[] { (reads, false), (writes, true) })
        {
            var tokens = await RefreshedAsync(setup, connection);
            await using var claude = await ConnectAsync(setup, (string)tokens["access_token"]!);
            Assert.Equal(asks, claude.ServerInstructions!.Contains("Corp SSO", StringComparison.Ordinal));
            Assert.Equal(asks, Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct))["signInAgain"] is not null);
        }
        // The consent page goes by the scopes it offers.
        using var later = await SignedInWithAsync(setup, key);
        foreach (var (scope, asks) in new[] { ("content:read", false), ("content:read content:write", true) })
        {
            var (url, _, _) = AuthorizeUrl(setup, scope);
            await later.FollowAsync(url, cancellationToken: Ct);
            await later.SignInAsync(null, cancellationToken: Ct);
            Assert.Contains("name=\"scope\"", later.Html, StringComparison.Ordinal);
            Assert.Equal(asks, later.Html!.Contains("data-sign-in-again", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("editor")]
    [InlineData("admin")]
    public async Task A_sign_in_that_reads_no_groups_confirms_no_roles(string role)
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        // The provider stays, but its groups aren't mapped any more.
        var configuration = MappedRoles(corp);
        configuration.Remove("Aronia:Identity:Providers:corp:RoleClaim");
        configuration.Remove("Aronia:Identity:Providers:corp:RoleMappings:cms-editors:0");
        await using var setup = await StartAsync(extra: configuration);
        var host = setup.Host;
        using (await NinaSignsInAsync(setup, corp))
        {
        }
        await using (var write = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await write.Identity.SetGrantsAsync(Nina, "provider:corp", [role], host.Clock.GetUtcNow(), Ct);
            await write.CommitAsync(Ct);
        }
        using var laptop = host.CreateAuthoringClient(await NinasTokenAsync(setup));
        host.Clock.Advance(TimeSpan.FromDays(6));
        using (await NinaSignsInAsync(setup, corp))
        {
        }
        (await laptop.GetJson("sites")).Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(1));
        using var again = await NinaSignsInAsync(setup, corp);
        var refused = (await laptop.GetJson("sites")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        // Signing in there wouldn't help, so nothing asks for it.
        Assert.Contains("'Corp SSO' doesn't give the roles you had from it here any more", (string?)refused["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("/auth/signin", (string?)refused["hint"], StringComparison.Ordinal);
        // Nor does the session that sign-in started count the role again.
        using var session = await SessionClientAsync(setup, again);
        (await session.GetJson("access")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        var access = (await session.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        var permissions = access["permissions"]!.AsArray().Select(p => (string)p!).ToList();
        Assert.Contains("content.read", permissions);
        Assert.DoesNotContain("content.write", permissions);
        Assert.DoesNotContain("roles.manage", permissions);
        Assert.True((bool)access["signInAgain"]![0]!["removed"]!);
    }

    [Theory]
    [InlineData("old", "editor", "old")]
    // The provider is there, but none of its groups map to the role any more.
    [InlineData("corp", "author", "Corp SSO")]
    public async Task Roles_a_provider_cant_give_any_more_say_so_instead_of_naming_its_sign_in(string provider, string role, string label)
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var setup = await StartAsync(extra: MappedRoles(corp));
        var host = setup.Host;
        using var first = await NinaSignsInAsync(setup, corp);
        using var key = new SoftwarePasskey();
        using (var page = await SessionClientAsync(setup, first))
        {
            await AddPasskeyAsync(setup, page, key, "Phone");
        }
        await using (var write = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct))
        {
            await write.Identity.SetGrantsAsync(Nina, "provider:corp", Array.Empty<string>(), host.Clock.GetUtcNow(), Ct);
            await write.Identity.SetGrantsAsync(Nina, "provider:" + provider, [role], host.Clock.GetUtcNow(), Ct);
            await write.CommitAsync(Ct);
        }
        var secret = await NinasTokenAsync(setup);
        host.Clock.Advance(TimeSpan.FromDays(8));
        using var laptop = host.CreateAuthoringClient(secret);
        var refused = (await laptop.GetJson("sites")).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
        Assert.Contains($"'{label}' doesn't give the roles you had from it here any more", (string?)refused["hint"], StringComparison.Ordinal);
        Assert.DoesNotContain("/auth/signin", (string?)refused["hint"], StringComparison.Ordinal);
        Assert.True((bool)refused["providerRemoved"]!);
        (await host.Authoring.PutJson($"users/{Nina}/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        using var later = await SignedInWithAsync(setup, key);
        using var session = await SessionClientAsync(setup, later);
        var access = (await session.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)access["signInAgain"]![0]!["removed"]!);
        Assert.True((bool)access["providerRoles"]![0]!["removed"]!);
        var (url, _, _) = AuthorizeUrl(setup);
        await later.FollowAsync(url, cancellationToken: Ct);
        await later.SignInAsync(null, cancellationToken: Ct);
        Assert.Contains("data-provider-removed", later.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("data-sign-in-again", later.Html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-1.00:00:00")]
    [InlineData("366")]
    [InlineData("3650000")]
    public async Task A_limit_out_of_range_is_refused_at_startup(string age)
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await StartedAsync(StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:MappedRolesMaxAge", age)))));
        Assert.Contains("MappedRolesMaxAge must be between 0 and 365 days", refused.ToString(), StringComparison.Ordinal);

        static async Task StartedAsync(Task<Setup> starting)
        {
            await using var setup = await starting;
        }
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
        await using (var setup = await StartAsync(extra: MappedRoles(corp, ("Aronia:Identity:MappedRolesMaxAge", "365"))))
        {
            using var browser = await NinaSignsInAsync(setup, corp);
            using var laptop = setup.Host.CreateAuthoringClient(await NinasTokenAsync(setup));
            Assert.NotNull((await laptop.GetJson("access")).Expect(HttpStatusCode.OK).Json["providerRoles"]);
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
