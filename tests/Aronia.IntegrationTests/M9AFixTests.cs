using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M8-C verification's fixes (M9-A): signing out keeps the session's approvals (an expired token isn't a stolen
/// one), while a revoke voids them and the review view says so as the publish gate counts it; a person's first passkey
/// is never a step-up a fresh password or single-factor provider sign-in made for itself.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static async Task<(string Changeset, string Hash)> ApprovedChangesetAsync(Setup setup, SignInBrowser browser)
    {
        var host = setup.Host;
        var (changeset, _) = await DraftChangesetAsync(host.Authoring);
        var hash = (string)(await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        using var ola = await SessionClientAsync(setup, browser);
        var approved = (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("approved", (string?)approved["state"]);
        return (changeset, hash);
    }

    [Fact]
    public async Task Signing_out_after_approving_keeps_the_approval()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, browser);

        // Ola signs out: her session's tokens stop working, but what she approved in it still counts.
        var token = await browser.SessionTokenAsync(host.Address!, Ct);
        Assert.Equal(204, await browser.SignOutAsync(host.Address!, (string?)token["csrf"], Ct));
        using (var ola = host.CreateAuthoringClient((string)token["access_token"]!))
        {
            (await ola.GetJson("changesets")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
        }
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("approved", (string?)view["state"]);
        Assert.True((bool)view["review"]!["approved"]!);
        Assert.True((bool)view["review"]!["approvals"]![0]!["current"]!);

        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
    }

    [Fact]
    public async Task Revoking_the_token_an_approval_was_given_with_voids_it_and_the_view_says_so()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, browser);

        // The token Ola approved with is revoked (a compromised credential): her approval no longer counts.
        var tokenId = await Database.ScalarTextAsync(host,
            "SELECT id::text FROM aronia.api_tokens WHERE user_id = 'ola@example.com' AND details ? 'session' ORDER BY created_at LIMIT 1");
        (await host.Authoring.PostJson($"tokens/{tokenId}/revoke")).Expect(HttpStatusCode.OK);

        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        Assert.True((bool)view["review"]!["approvalStale"]!);
        Assert.False((bool)view["review"]!["approvals"]![0]!["current"]!);
        var diff = (await host.Authoring.GetJson($"changesets/{changeset}/diff")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)diff["state"]);
        Assert.False((bool)diff["review"]!["approved"]!);

        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task A_single_factor_provider_sign_in_can_neither_register_a_first_passkey_nor_approve()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        var now = host.Clock.GetUtcNow().ToUnixTimeSeconds();

        // Kari signs in through the provider with a password only, just now: signed in, but no step-up.
        var (single, singleToken) = await ProviderSessionAsync(setup, new JsonObject { ["amr"] = new JsonArray("pwd"), ["auth_time"] = now });
        using (single)
        {
            Assert.Null((string?)singleToken["session"]!["steppedUpAt"]);
            using var kari = host.CreateAuthoringClient((string)singleToken["access_token"]!);
            kari.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
            Assert.Equal(0, (int)(await kari.GetJson("passkeys")).Expect(HttpStatusCode.OK).Json["signIn"]!["passkeys"]!);
            // No passkey of her own from this session: it would be a lasting second factor the provider never vouched for.
            var refused = (await kari.PostJson("passkeys/options")).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
            Assert.Contains("recovery link", (string?)refused["hint"], StringComparison.Ordinal);
            Assert.DoesNotContain("invitation", (string?)refused["hint"], StringComparison.OrdinalIgnoreCase);
            (await kari.PostJson("passkeys", new JsonObject { ["credential"] = "{}" })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
            (await kari.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        }

        // With the provider's multi-factor sign-in, just now, she is stepped up: her first passkey may come from that session.
        var (strong, strongToken) = await ProviderSessionAsync(setup, new JsonObject { ["amr"] = new JsonArray("pwd", "mfa"), ["auth_time"] = now });
        using (strong)
        {
            using var kari = host.CreateAuthoringClient((string)strongToken["access_token"]!);
            kari.DefaultRequestHeaders.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
            using var device = new SoftwarePasskey();
            var options = (await kari.PostJson("passkeys/options")).Expect(HttpStatusCode.OK).Json["options"]!;
            var credential = device.Create(options.ToJsonString(), host.Address!.GetLeftPart(UriPartial.Authority));
            (await kari.PostJson("passkeys", new JsonObject { ["credential"] = credential, ["name"] = "Laptop" })).Expect(HttpStatusCode.Created);
        }
        Assert.Contains("user.passkeyAdded", (await EventsAsync(setup)).Select(e => (string?)e["type"]));
    }

    [Fact]
    public async Task A_password_sign_in_can_neither_register_a_passkey_nor_approve()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true", ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");

        // A session that began with a password (as one set from an invitation link does): never a step-up.
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.user_sessions (id, user_id, secret_hash, method, authenticated_at, created_at, expires_at)
            VALUES (gen_random_uuid(), 'ola@example.com', $3, 'password', $1, $1, $2)
            """, host.Clock.GetUtcNow(), host.Clock.GetUtcNow().AddHours(12), new byte[] { 1, 2, 3 });
        var sessionId = Guid.Parse((await Database.ScalarTextAsync(host, "SELECT id::text FROM aronia.user_sessions WHERE user_id = 'ola@example.com'"))!);
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        var ola = Operations.Actor.ForUser("ola@example.com", access, ["*"]) with
        {
            SessionId = sessionId,
            Permissions = Operations.Access.AccessRules.Effective(Operations.Access.AccessRules.Granted(["editor"], access.AllRoles), ["*"]),
        };
        var begin = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.Executor.ExecuteAsync(new Operations.Users.BeginPasskeyRegistration(), new Operations.ExecutionOptions(ola), Ct));
        Assert.Equal("stepUpRequired", begin.Problem.Reason);
        var approve = await Assert.ThrowsAsync<Problems.ProblemException>(() => host.Executor.ExecuteAsync(
            new Operations.Changesets.ApproveChangeset { Changeset = Guid.Parse(changeset), ContentHash = hash }, new Operations.ExecutionOptions(ola), Ct));
        Assert.Equal("stepUpRequired", approve.Problem.Reason);
    }
}

/// <summary>A publish that rebases nothing still removes a shared draft that changes nothing (M9-A, property seed apyqVooaFc12).</summary>
public sealed class RepublishFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_changeset_republishing_an_unpublished_entry_unchanged_removes_the_empty_shared_draft()
    {
        await using var host = await Hosts.StartAsync();
        var author = (string)(await host.Authoring.PostJson("entries", Entries.Author("Ada"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{author}/publish")).Expect(HttpStatusCode.OK);

        // A changeset's draft of her that ends up changing nothing (edited, then set back).
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Back and forth" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PatchJson($"entries/{author}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["name"] = "Ada" } })).Expect(HttpStatusCode.OK);

        // Unpublishing leaves an empty shared draft of each part, so that publishing again brings her back.
        (await host.Authoring.PostJson($"entries/{author}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.NotEqual(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.drafts WHERE entry_id = '{author}' AND changeset_id IS NULL AND changed_fields = '{{}}'"));

        // The changeset publishes her invariant part again with the same values: nothing to rebase, and the spent shared
        // draft of that part goes (the variant's stays: the changeset didn't publish it).
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.parts WHERE entry_id = '{author}' AND locale = '' AND published_version_id IS NOT NULL"));
        Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.drafts WHERE entry_id = '{author}' AND locale = ''"));
        Assert.Equal(1, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.drafts WHERE entry_id = '{author}' AND locale <> '' AND changeset_id IS NULL"));
    }
}
