using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The M9-B1 verification's fixes outside GraphQL (M9-B2): <c>changesets.list?state=approved|in_review</c> pages until it
/// has <c>limit</c> matches (an older match isn't missed behind newer changesets of the other state), and every revoking
/// path voids for good what was approved with a token it revokes: a connection's revoke, a reused refresh token, a
/// client's rotation and removal, and a recovery that revokes the rest.
/// </summary>
public sealed partial class RemoteMcpTests
{
    /// <summary>Makes the changeset's approval name <paramref name="tokenId"/>, as if it had been given with that token.</summary>
    private static Task PointApprovalAtAsync(Setup setup, string changeset, string tokenId) => Database.ExecuteAsync(setup.Host,
        "UPDATE aronia.changeset_reviews SET actor = jsonb_set(actor, '{tokenId}', to_jsonb($2::text)) WHERE changeset_id = $1::uuid AND kind = 'approved'", changeset, tokenId);

    private static Task<string?> TokenIdAsync(Setup setup, string token) => Database.ScalarTextAsync(setup.Host,
        "SELECT id::text FROM aronia.api_tokens WHERE token_hash = decode($1, 'hex')", Convert.ToHexStringLower(OperationExecutor.HashToken(token)));

    private static Task<string?> VoidedAtAsync(Setup setup, string changeset) => Database.ScalarTextAsync(setup.Host,
        "SELECT coalesce(max(voided_at)::text, '') FROM aronia.changeset_reviews WHERE changeset_id = $1::uuid AND kind = 'approved'", changeset);

    /// <summary>After the revoke: the approval is voided and the changeset back in review, and so it stays once the token rows are purged. With <paramref name="swept"/> its stored state waits for the next sweep.</summary>
    private static async Task AssertVoidedForGoodAsync(Setup setup, string changeset, string hash, bool swept = false)
    {
        var host = setup.Host;
        Assert.NotEqual("", await VoidedAtAsync(setup, changeset));
        Assert.Equal(swept ? "approved" : "in_review", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1::uuid", changeset));
        Assert.Equal("in_review", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["state"]);
        Assert.Equal("voided", (string?)(await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json["review"]!["history"]!.AsArray().Last()!["kind"]);
        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        Assert.Equal("in_review", await Database.ScalarTextAsync(host, "SELECT state FROM aronia.changesets WHERE id = $1::uuid", changeset));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        Assert.False((bool)view["review"]!["approved"]!);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }

    [Fact]
    public async Task The_list_pages_until_it_finds_approved_changesets_behind_newer_ones_in_review()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (approved, _) = await ApprovedChangesetAsync(setup, browser);
        // Sixty newer changesets in review: more than a page of the stored states the list reads at a time.
        var newer = new List<string>();
        for (var i = 0; i < 60; i++)
        {
            host.Clock.Advance(TimeSpan.FromSeconds(1));
            var (id, _) = await DraftChangesetAsync(host.Authoring, $"Newer {i}");
            (await host.Authoring.PostJson($"changesets/{id}/request-review")).Expect(HttpStatusCode.OK);
            newer.Add(id);
        }
        var found = (await host.Authoring.GetJson("changesets?state=approved&limit=1")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(approved, (string?)Assert.Single(found)!["id"]);
        var inReview = (await host.Authoring.GetJson("changesets?state=in_review&limit=5")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(newer.AsEnumerable().Reverse().Take(5), inReview.Select(i => (string?)i!["id"]));

        // Demoted, the approver's approval stops counting: the oldest changeset now lists as in review, at the end.
        (await host.Authoring.PutJson("users/ola@example.com/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        Assert.Empty((await host.Authoring.GetJson("changesets?state=approved&limit=1")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        var all = (await host.Authoring.GetJson("changesets?state=in_review&limit=100")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Equal(61, all.Count);
        Assert.Equal(approved, (string?)all[^1]!["id"]);
    }

    [Fact]
    public async Task Revoking_a_connection_voids_an_approval_given_with_its_token_for_good()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        using var reviewer = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, reviewer);
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        var tokenId = (await TokenIdAsync(setup, (string)tokens["access_token"]!))!;
        await PointApprovalAtAsync(setup, changeset, tokenId);
        Assert.Equal("", await VoidedAtAsync(setup, changeset));

        var connection = await Database.ScalarTextAsync(setup.Host, "SELECT details ->> 'authorization' FROM aronia.api_tokens WHERE id = $1::uuid", tokenId);
        (await setup.Host.Authoring.PostJson($"connections/{connection}/revoke")).Expect(HttpStatusCode.OK);
        await AssertVoidedForGoodAsync(setup, changeset, hash);
    }

    [Fact]
    public async Task A_reused_refresh_token_voids_an_approval_given_with_its_connections_token_for_good()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        using var reviewer = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, reviewer);
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser);
        var (status, refreshed) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.True(status == HttpStatusCode.OK, refreshed.ToJsonString());
        await PointApprovalAtAsync(setup, changeset, (await TokenIdAsync(setup, (string)refreshed["access_token"]!))!);
        Assert.Equal("", await VoidedAtAsync(setup, changeset));

        setup.Host.Clock.Advance(TimeSpan.FromMinutes(1));
        (status, var reused) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = (string)tokens["refresh_token"]!, ["client_id"] = setup.ClientId });
        Assert.Equal("invalid_grant", (string?)reused["error"]);
        await AssertVoidedForGoodAsync(setup, changeset, hash);
    }

    [Theory]
    [InlineData("rotate-secret")]
    [InlineData("delete")]
    public async Task Rotating_or_removing_a_client_voids_an_approval_given_with_its_token_for_good(string action)
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var reviewer = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, reviewer);
        var created = (await host.Authoring.PostJson("clients", new JsonObject { ["name"] = "Import pipeline", ["roles"] = new JsonArray("author") })).Expect(HttpStatusCode.Created).Json;
        var clientId = (string)created["client"]!["id"]!;
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/oauth/token"))
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Uri.EscapeDataString(clientId)}:{Uri.EscapeDataString((string)created["secret"]!)}")));
        var response = await http.SendAsync(request, Ct);
        var token = (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["access_token"]!;
        await PointApprovalAtAsync(setup, changeset, (await TokenIdAsync(setup, token))!);
        Assert.Equal("", await VoidedAtAsync(setup, changeset));

        (await host.Authoring.PostJson($"clients/{clientId}/{action}")).Expect(HttpStatusCode.OK);
        await AssertVoidedForGoodAsync(setup, changeset, hash);
    }

    [Fact]
    public async Task A_recovery_that_revokes_the_rest_voids_the_approvers_approval_for_good()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        using var reviewer = await ReviewerAsync(setup);
        var (changeset, hash) = await ApprovedChangesetAsync(setup, reviewer);
        Assert.Equal("", await VoidedAtAsync(setup, changeset));

        await RequestRecoveryAsync(setup, "ola@example.com");
        using var tablet = new SignInBrowser();
        await tablet.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "recovery"), revokeOthers: true, cancellationToken: Ct);
        await AssertVoidedForGoodAsync(setup, changeset, hash, swept: true);
    }

    [Fact]
    public async Task A_schema_approval_goes_once_another_schema_is_applied_and_releases_a_revoked_approvers_token()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var applied = await Database.ScalarTextAsync(host, "SELECT hash FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1");
        var token = await host.ExecuteAsync(new Operations.Tokens.CreateToken { Name = "old approver" });
        var tokenId = token.Token.Id.ToString();
        // An approval of a plan from an earlier schema (by a token since revoked and expired) and one from the applied schema.
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.schema_approvals (plan_hash, from_hash, to_hash, approver, method, approved_at) VALUES
              ('sha256:stale', 'sha256:earlier', $1, jsonb_build_object('kind', 'user', 'id', 'ola@example.com', 'tokenId', $2::text), 'passkey', now()),
              ('sha256:live', $1, 'sha256:next', jsonb_build_object('kind', 'user', 'id', 'ola@example.com', 'tokenId', $2::text), 'passkey', now())
            """, applied!, tokenId);
        await Database.ExecuteAsync(host, "UPDATE aronia.api_tokens SET kind = 'oauth', revoked_at = '2000-01-01', expires_at = '2000-01-01' WHERE id = $1::uuid", tokenId);

        host.Clock.Advance(TimeSpan.FromDays(2));
        await RunRetentionAsync(setup);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_approvals WHERE plan_hash = 'sha256:stale'"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_approvals WHERE plan_hash = 'sha256:live'"));
        // The live approval still names the revoked token, so its row stays (it says the approval can't act).
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE id = $1::uuid", Guid.Parse(tokenId)));

        // Once the next schema is applied, that approval goes too, and the token row with it.
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by, history)
            SELECT gen_random_uuid(), number + 1, 'sha256:next', manifest, plan, now(), applied_by, history FROM aronia.schema_revisions ORDER BY number DESC LIMIT 1
            """);
        await RunRetentionAsync(setup);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.schema_approvals"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens WHERE id = $1::uuid", Guid.Parse(tokenId)));
    }
}
