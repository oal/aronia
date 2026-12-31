using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// M15-B: what the admin's People section needs from the core (docs/spec/13-admin.md#people): users.list searched by a
/// text and filtered by state, with each invited user's pending invitation; users.revokeInvitation; users.setRoles
/// refusing to take roles.manage away from the caller; access.mine's rows for entries outside any site.
/// </summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task People_lists_search_and_filter_users_and_a_pending_invitation_can_be_revoked_and_sent_again()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:people:0"] = "users.manage",
            ["Aronia:Access:Roles:people:1"] = "content.read",
            ["Aronia:Access:Grants:hr@example.com:Roles:0"] = "people",
            ["Aronia:Access:Grants:boss@example.com:Roles:0"] = "admin",
        });
        var host = setup.Host;
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        async Task<HttpClient> AsAsync(string user)
        {
            var token = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
                new Operations.ExecutionOptions(Operations.Actor.ForUser(user, access, ["*"])), Ct);
            return host.CreateAuthoringClient(token.Secret);
        }
        await InviteAsync(setup, "kari@example.com", "Kari Nordmann", "editor");
        await InviteAsync(setup, "ola@example.com", "Ola Hansen", "author");
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "per@example.com", ["name"] = "Per", ["language"] = "nb" })).Expect(HttpStatusCode.Created);
        using (var browser = new SignInBrowser())
        {
            await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        }
        (await host.Authoring.PostJson("users/per@example.com/disable")).Expect(HttpStatusCode.OK);

        // Search by a text in the id, email or name (case-insensitive), and filter by state.
        static List<string?> Ids(JsonNode page) => [.. page["items"]!.AsArray().Select(i => (string?)i!["id"])];
        Assert.Equal(["kari@example.com"], Ids((await host.Authoring.GetJson("users?q=NORDMANN")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(["ola@example.com"], Ids((await host.Authoring.GetJson("users?q=ola@")).Expect(HttpStatusCode.OK).Json));
        Assert.Empty(Ids((await host.Authoring.GetJson("users?q=%25")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(["kari@example.com"], Ids((await host.Authoring.GetJson("users?state=invited")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal(["per@example.com"], Ids((await host.Authoring.GetJson("users?state=disabled")).Expect(HttpStatusCode.OK).Json));
        Assert.Contains("ola@example.com", Ids((await host.Authoring.GetJson("users?state=active")).Expect(HttpStatusCode.OK).Json));
        Assert.Equal("badInput", (string?)(await host.Authoring.GetJson("users?state=gone")).Expect(HttpStatusCode.BadRequest).Json["reason"]);

        // Each row: state, roles and their source, sign-in methods, last sign-in, and an invited user's pending invitation.
        var kari = (await host.Authoring.GetJson("users/kari@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("invited", (string?)kari["state"]);
        var expires = DateTimeOffset.Parse((string)kari["invitationExpiresAt"]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((expires - host.Clock.GetUtcNow().AddDays(7)).Duration() < TimeSpan.FromSeconds(1), $"{expires}");
        // Kari is an editor in configuration (read-only in the admin) and by assignment.
        Assert.Contains(kari["roles"]!.AsArray(), r => (string?)r!["role"] == "editor" && (string?)r["source"] == "configuration");
        Assert.Contains(kari["roles"]!.AsArray(), r => (string?)r!["role"] == "editor" && (string?)r["source"] == "assigned");
        var ola = (await host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)ola["state"]);
        Assert.Null(ola["invitationExpiresAt"]);
        Assert.Equal(1, (int)ola["signIn"]!["passkeys"]!);
        Assert.NotNull(ola["lastSignInAt"]);

        // Revoking: users.manage acting on a user whose permissions it holds; the link stops working; the user stays
        // invited, with roles; inviting again sends a new link. Revoking again changes nothing.
        using var hr = await AsAsync("hr@example.com");
        Assert.Equal("missingPermission", (string?)(await hr.PostJson("users/kari@example.com/invitation/revoke")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        var link = LinkIn(LastTo(setup, "kari@example.com"), "invitation");
        var revoked = (await host.Authoring.PostJson("users/kari@example.com/invitation/revoke")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("invited", (string?)revoked["state"]);
        Assert.Null(revoked["invitationExpiresAt"]);
        Assert.Contains(revoked["roles"]!.AsArray(), r => (string?)r!["source"] == "assigned");
        Assert.Single(await EventsAsync(setup, "user.invitationRevoked"));
        (await host.Authoring.PostJson("users/kari@example.com/invitation/revoke")).Expect(HttpStatusCode.OK);
        Assert.Single(await EventsAsync(setup, "user.invitationRevoked"));
        using (var browser = new SignInBrowser())
        {
            await Assert.ThrowsAnyAsync<Exception>(() => browser.RegisterPasskeyAsync(link, cancellationToken: Ct));
        }
        var again = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "kari@example.com" })).Expect(HttpStatusCode.Created).Json;
        Assert.NotNull(again["user"]!["invitationExpiresAt"]);
        Assert.Contains(again["user"]!["roles"]!.AsArray(), r => (string?)r!["source"] == "assigned");
        Assert.Equal("Kari Nordmann", (string?)again["user"]!["name"]);
        // A user who has signed in has no invitation to revoke.
        Assert.Equal("userExists", (string?)(await host.Authoring.PostJson("users/ola@example.com/invitation/revoke")).Expect(HttpStatusCode.Conflict).Json["reason"]);
        // The dry run equals the call (the write fixtures check that too).
        (await host.Authoring.PostJson("users/kari@example.com/invitation/revoke?dryRun=true")).Expect(HttpStatusCode.OK);
        Assert.NotNull((await host.Authoring.GetJson("users/kari@example.com")).Json["invitationExpiresAt"]);
    }

    [Fact]
    public async Task Nobody_takes_roles_manage_away_from_themselves_unless_they_hold_it_otherwise()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Grants:root@example.com:Roles:0"] = "admin",
        });
        var host = setup.Host;
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        async Task<HttpClient> AsAsync(string user)
        {
            // The token's rights are read again from the user's grants (stored ones included) when it is used.
            var token = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
                new Operations.ExecutionOptions(Operations.Actor.ForUser(user, access, ["*"]) with { Permissions = ["*"] }), Ct);
            return host.CreateAuthoringClient(token.Secret);
        }
        // An administrator assigned in storage (not in configuration).
        await InviteAsync(setup, "anne@example.com", "Anne", "admin");
        using var anne = await AsAsync("anne@example.com");
        var refused = (await anne.PutJson("users/anne@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Forbidden).Json;
        Assert.Equal("ownUser", (string?)refused["reason"]);
        Assert.Contains("roles.manage", (string?)refused["detail"], StringComparison.Ordinal);
        Assert.Equal("admin", (string?)(await anne.GetJson("users/anne@example.com")).Json["roles"]![0]!["role"]);
        // Adding a role to yourself (within your permissions) is fine.
        (await anne.PutJson("users/anne@example.com/roles", new JsonObject { ["roles"] = new JsonArray("admin", "editor") })).Expect(HttpStatusCode.OK);
        // Someone else may take it away.
        using var root = await AsAsync("root@example.com");
        (await root.PutJson("users/anne@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.OK);
        // An administrator granted in configuration may drop an assigned role of theirs: configuration keeps roles.manage.
        await InviteAsync(setup, "root@example.com", "Root", "admin");
        (await root.PutJson("users/root@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.OK);
        (await root.PutJson("users/root@example.com/roles", new JsonObject { ["roles"] = new JsonArray() })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Access_mine_says_how_entries_outside_any_site_publish()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Approvals:Types:0"] = "author",
        });
        var mine = (await setup.Host.Authoring.GetJson("access")).Expect(HttpStatusCode.OK).Json;
        var unsited = mine["unsited"]!.AsArray();
        Assert.DoesNotContain(unsited, t => (string?)t!["type"] == "article");
        var author = unsited.Single(t => (string?)t!["type"] == "author")!;
        Assert.False((bool)author["publishDirectly"]!);
        Assert.NotNull((string?)author["publishApproval"]);
        Assert.Contains(unsited, t => (string?)t!["type"] == "tag" && (bool)t!["publishDirectly"]!);
        // Only the types entries.create takes without a site: no page, singleton (menu), redirect or [AllowedIn] type
        // (siteSettings, a singleton limited to the main site; article, a page limited to it).
        Assert.Equal(["audio", "author", "hero", "image", "tag", "video"], unsited.Select(t => (string)t!["type"]!).Order(StringComparer.Ordinal));
    }
}
