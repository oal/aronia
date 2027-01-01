using System.Net;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// M8-B2's done-when (docs/spec/12-roadmap.md): a changeset goes open → in_review → approved → published with the
/// approval of a person who stepped up with a passkey in a first-party session; an edit after approval makes it stale;
/// four-eyes refuses an author; tokens can't approve; the policy refuses an agent's unapproved publish.
/// </summary>
public sealed partial class RemoteMcpTests
{
    /// <summary>Ola, an editor with a passkey, signed in on the host's pages (her browser holds the session).</summary>
    private static async Task<SignInBrowser> ReviewerAsync(Setup setup, string email = "ola@example.com")
    {
        await InviteAsync(setup, email, "Ola", "editor");
        var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, email), "invitation"), cancellationToken: Ct);
        return browser;
    }

    private static async Task<HttpClient> SessionClientAsync(Setup setup, SignInBrowser browser)
    {
        var token = await browser.SessionTokenAsync(setup.Host.Address!, Ct);
        Assert.StartsWith("aro_", (string?)token["access_token"], StringComparison.Ordinal);
        return setup.Host.CreateAuthoringClient((string)token["access_token"]!);
    }

    private static async Task<(string Id, string Hash)> DraftChangesetAsync(HttpClient author, string title = "Spring campaign")
    {
        var id = (string)(await author.PostJson("changesets", new JsonObject { ["title"] = title })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await author.PostJson("entries", new JsonObject { ["type"] = "author", ["changeset"] = id, ["fields"] = new JsonObject { ["name"] = "Ada" } })).Expect(HttpStatusCode.Created);
        var view = (await author.GetJson($"changesets/{id}")).Expect(HttpStatusCode.OK).Json;
        return (id, (string)view["contentHash"]!);
    }

    [Fact]
    public async Task A_changeset_is_reviewed_approved_by_a_person_who_stepped_up_with_a_passkey_and_published()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true", ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);

        // Publishing needs an approval here; there is none yet.
        var refused = (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        Assert.Equal($"/admin/changesets/{changeset}", (string?)refused["approvalPath"]);
        Assert.Equal("changesets.requestReview", (string?)refused["fix"]!["operation"]);

        // Requesting a review validates it, keeps a review checkpoint of each draft, and moves it to in_review.
        var reviewing = (await host.Authoring.PostJson($"changesets/{changeset}/request-review", new JsonObject { ["comment"] = "Ready for Monday" }))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)reviewing["state"]);
        Assert.Equal("Ready for Monday", (string?)reviewing["review"]!["requested"]!["comment"]);
        Assert.Equal(await CountAsync(setup, $"SELECT count(*) FROM aronia.drafts WHERE changeset_id = '{changeset}'"),
            await CountAsync(setup, "SELECT count(*) FROM aronia.versions WHERE kind = 'checkpoint' AND reason = 'review'"));

        // A token with API scopes alone can't approve: not the development token, not a personal access token.
        (await host.Authoring.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "personRequired");
        using (var pat = host.CreateAuthoringClient(await TokenForAsync(setup, "ola@example.com", ["content:read", "content:write", "content:publish", "admin"])))
        {
            (await pat.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "personRequired");
        }

        // A session-bound token, but the passkey sign-in was too long ago: step up first.
        host.Clock.Advance(TimeSpan.FromMinutes(11));
        using var ola = await SessionClientAsync(setup, browser);
        var stale = (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        var stepUp = new Uri(host.Address!, (string)stale["stepUp"]!);
        Assert.Equal($"/admin/changesets/{changeset}", (await browser.StepUpAsync(stepUp, cancellationToken: Ct)).AbsolutePath);

        // Approving binds to the content hash the approver saw.
        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = "sha256:other" })).Problem(HttpStatusCode.Conflict, "conflict", "contentChanged");
        var approved = (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash, ["comment"] = "Looks good" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("approved", (string?)approved["state"]);
        Assert.True((bool)approved["review"]!["approved"]!);
        var approval = approved["review"]!["approvals"]!.AsArray().Single()!;
        Assert.Equal("ola@example.com", (string?)approval["by"]!["id"]);
        Assert.Equal("passkey", (string?)approval["method"]);
        Assert.Equal(hash, (string?)approval["contentHash"]);

        // An edit after the approval drops it: back in review, and publishing says the approval is stale.
        var entry = (string)(await host.Authoring.GetJson($"changesets/{changeset}")).Json["entries"]![0]!["id"]!;
        (await host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
        var edited = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)edited["state"]);
        Assert.True((bool)edited["review"]!["approvalStale"]!);
        Assert.False((bool)edited["review"]!["approvals"]![0]!["current"]!);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");

        // Approved again as it is now, it publishes.
        var newHash = (string)edited["contentHash"]!;
        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = newHash })).Expect(HttpStatusCode.OK);
        var published = (await host.Authoring.PostJson($"changesets/{changeset}/publish", new JsonObject { ["contentHash"] = newHash })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)published["changeset"]!["state"]);
        Assert.Equal(1, await CountAsync(setup, "SELECT count(*) FROM aronia.published_documents WHERE type = 'author'"));

        // The review is in the event log, with the approver as the actor.
        var types = (await EventsAsync(setup)).Select(e => (string?)e["type"]).ToList();
        Assert.Contains("changeset.reviewRequested", types);
        Assert.Contains("changeset.approvalDropped", types);
        var approvedEvent = (await EventsAsync(setup, "changeset.approved")).Last();
        Assert.Equal("ola@example.com", (string?)approvedEvent["actor"]!["id"]);
        Assert.Equal("passkey", (string?)approvedEvent["payload"]!["method"]);
    }

    /// <summary>The publish gate takes the approver's access lock: held, it is a wait, never an approver who can't approve any more (issue 730).</summary>
    [Fact]
    public async Task A_publish_and_a_due_changeset_wait_for_the_approvers_busy_access_lock_and_keep_the_approval()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true", ["Aronia:Storage:EntriesWait"] = "00:00:01" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        var (now, nowHash) = await DraftChangesetAsync(host.Authoring, "Now");
        var (later, laterHash) = await DraftChangesetAsync(host.Authoring, "Later");
        foreach (var changeset in new[] { now, later })
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        }
        (await ola.PostJson($"changesets/{now}/approve", new JsonObject { ["contentHash"] = nowHash })).Expect(HttpStatusCode.OK);
        (await ola.PostJson($"changesets/{later}/approve", new JsonObject { ["contentHash"] = laterHash })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{later}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        var publisher = host.Services.GetRequiredService<DueWorkPublisher>();

        await using (await HoldAccessAsync(host, "ola@example.com"))
        {
            (await host.Authoring.PostJson($"changesets/{now}/publish")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "writeBusy");
            // SQLite's loop waits for the one writer as long as it takes.
            if (!SqliteTestStorage.Selected)
            {
                Assert.Equal(0, await publisher.RunDueAsync(Ct));
            }
        }
        Assert.Equal("scheduled", (string?)(await host.Authoring.GetJson($"changesets/{later}")).Expect(HttpStatusCode.OK).Json["state"]);
        (await host.Authoring.PostJson($"changesets/{now}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await publisher.RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await host.Authoring.GetJson($"changesets/{later}")).Expect(HttpStatusCode.OK).Json["state"]);
    }

    private static async Task<IStorageSession> HoldAccessAsync(AroniaTestHost host, string user)
    {
        var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await session.Identity.LockUserAccessAsync(user, exclusive: true, Ct);
        return session;
    }

    /// <summary>A shared draft's text stays its writer's when a colleague takes it into a changeset.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task With_four_eyes_whoever_wrote_a_shared_draft_the_changeset_took_in_cant_approve_it(bool scheduled)
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:FourEyes"] = "true", ["Aronia:Approvals:Required"] = scheduled ? "true" : "false" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        using var colleague = await ReviewerAsync(setup, "per@example.com");
        using var per = await SessionClientAsync(setup, colleague);
        var entry = await Entries.CreateAsync(host, Entries.Author("Ada", "Writes"));
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Spring" })).Expect(HttpStatusCode.Created).Json["id"]!;
        if (scheduled)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = entry, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
            var first = (string)(await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
            (await per.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = first })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(2).ToString("O") })).Expect(HttpStatusCode.OK);
        }

        // Ola writes in the shared draft. She never writes in the changeset.
        (await ola.PatchJson($"entries/{entry}", new JsonObject { ["target"] = "shared", ["set"] = new JsonObject { ["name"] = "Ada Lovelace" } })).Expect(HttpStatusCode.OK);
        if (scheduled)
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/update-scheduled")).Expect(HttpStatusCode.OK);
        }
        else
        {
            (await host.Authoring.PostJson($"changesets/{changeset}/entries", new JsonObject { ["entry"] = entry, ["from"] = "shared" })).Expect(HttpStatusCode.OK);
            (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        }
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("in_review", (string?)view["state"]);
        var hash = (string)view["contentHash"]!;

        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "authorCannotApprove");
        (await per.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task With_four_eyes_whoever_wrote_to_the_changeset_cant_approve_it()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:FourEyes"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, browser);
        // Ola writes to it herself: she is an author.
        var (changeset, _) = await DraftChangesetAsync(ola);
        var hash = (string)(await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json["contentHash"]!;
        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "authorCannotApprove");

        // A colleague who didn't write to it approves.
        using var colleague = await ReviewerAsync(setup, "per@example.com");
        using var per = await SessionClientAsync(setup, colleague);
        Assert.Equal("approved", (string?)(await per.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK).Json["state"]);

        // A rejection sends it back to open, with the comment; its approvals stop counting.
        var rejected = (await per.PostJson($"changesets/{changeset}/reject", new JsonObject { ["comment"] = "Wrong spelling" })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("open", (string?)rejected["state"]);
        Assert.Equal("Wrong spelling", (string?)rejected["review"]!["rejected"]!["comment"]);
        Assert.False((bool)rejected["review"]!["approved"]!);
        Assert.Empty(rejected["review"]!["approvals"]!.AsArray());
    }

    [Fact]
    public async Task Where_the_policy_reserves_publishing_for_people_an_agents_unapproved_publish_is_refused()
    {
        // Production's default (agent clients publish only with a person's approval), set explicitly on this development host.
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Clients:0"] = "agent" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        agent.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        var created = (await agent.PostJson("entries", new JsonObject { ["type"] = "author", ["fields"] = new JsonObject { ["name"] = "Proposed" } })).Expect(HttpStatusCode.Created).Json;
        var changeset = (string)created["target"]!["changeset"]!["id"]!;

        // Neither the changeset nor the entry directly: there is nothing approved to publish.
        var dry = await agent.PostJson($"changesets/{changeset}/publish?dryRun=true");
        dry.Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");
        var shared = (string)(await host.Authoring.PostJson("entries", Entries.Author("Shared draft"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await agent.PostJson($"entries/{shared}/publish")).Problem(HttpStatusCode.Forbidden, "refused", "approvalRequired");

        // The agent asks for a review; a person approves on the approval page; then the agent may publish (confirming as agents do).
        var review = (await agent.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal($"/admin/changesets/{changeset}", (string?)review["review"]!["approvalPath"]);
        using var ola = await SessionClientAsync(setup, browser);
        (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = (string)review["contentHash"]! })).Expect(HttpStatusCode.OK);
        var confirm = (await agent.PostJson($"changesets/{changeset}/publish?dryRun=true")).Expect(HttpStatusCode.OK).Header("Aronia-Confirm-Token")!;
        (await agent.PostJson($"changesets/{changeset}/publish", null, r => r.Headers.Add("Aronia-Confirm-Token", confirm))).Expect(HttpStatusCode.OK);
        // A person publishing directly isn't held back by the agent rule.
        var direct = (await host.Authoring.PostJson("entries", Entries.Author("Direct"))).Expect(HttpStatusCode.Created).Json;
        (await host.Authoring.PostJson($"entries/{direct["entry"]!["id"]}/publish")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task An_approval_counts_only_while_its_approver_can_still_approve()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        using var browser = await ReviewerAsync(setup);
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        using (var ola = await SessionClientAsync(setup, browser))
        {
            (await ola.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK);
        }
        // Ola loses the right to approve (a viewer now): the approval she gave doesn't count any more.
        (await host.Authoring.PutJson("users/ola@example.com/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/publish")).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
    }
}

public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task A_person_signed_in_through_the_identity_provider_steps_up_with_its_multi_factor_sign_in()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true" });
        var host = setup.Host;
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);

        // Kari signs in to the host's own pages through the provider: a password there, so no step-up yet.
        using var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(host.Address!, $"/auth/signin?return={Uri.EscapeDataString($"/admin/changesets/{changeset}")}"), cancellationToken: Ct);
        var landed = await browser.SignInAsync("oidc", new Uri(host.Address!, $"/admin/changesets/{changeset}"), Ct);
        Assert.Equal($"/admin/changesets/{changeset}", landed.AbsolutePath);
        using var kari = await SessionClientAsync(setup, browser);
        var refused = (await kari.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        var stepUp = new Uri(host.Address!, (string)refused["stepUp"]!);

        // A fresh sign-in without a second factor doesn't count.
        setup.Oidc.User = setup.Oidc.User with { Claims = new JsonObject { ["amr"] = new JsonArray("pwd"), ["auth_time"] = host.Clock.GetUtcNow().ToUnixTimeSeconds() } };
        var weak = await Assert.ThrowsAsync<SignInBrowserException>(() => browser.StepUpAsync(stepUp, "oidc", Ct));
        Assert.Equal(403, weak.Status);

        // With one (amr mfa), it does.
        setup.Oidc.User = setup.Oidc.User with { Claims = new JsonObject { ["amr"] = new JsonArray("pwd", "mfa"), ["auth_time"] = host.Clock.GetUtcNow().ToUnixTimeSeconds() } };
        Assert.Equal($"/admin/changesets/{changeset}", (await browser.StepUpAsync(stepUp, "oidc", Ct)).AbsolutePath);
        var approved = (await kari.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("oidc:oidc", (string?)approved["review"]!["approvals"]![0]!["method"]);
    }

    [Fact]
    public async Task A_provider_that_sends_no_second_factor_claim_steps_up_only_when_configured_to()
    {
        // v1 readiness #14: a provider that always asks for a second factor but sends no amr/acr for it could never step up:
        // "both rules empty" wasn't something configuration can say (an empty list binds as none). StepUpAnySignIn says it,
        // but the sign-in must still be fresh by the provider's auth_time: one without it (Dex v2.44 sends none, not even
        // with prompt=login and max_age) never steps up, so Dex's users step up with a passkey.
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Required"] = "true", ["Aronia:Identity:Oidc:StepUpAnySignIn"] = "true" });
        var host = setup.Host;
        var (changeset, hash) = await DraftChangesetAsync(host.Authoring);
        (await host.Authoring.PostJson($"changesets/{changeset}/request-review")).Expect(HttpStatusCode.OK);
        using var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(host.Address!, $"/auth/signin?return={Uri.EscapeDataString($"/admin/changesets/{changeset}")}"), cancellationToken: Ct);
        await browser.SignInAsync("oidc", new Uri(host.Address!, $"/admin/changesets/{changeset}"), Ct);
        using var kari = await SessionClientAsync(setup, browser);
        var refused = (await kari.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");

        // A fresh sign-in with no claims about factors counts; one without auth_time, or a stale one, still doesn't.
        setup.Oidc.User = setup.Oidc.User with { Claims = new JsonObject() };
        var noAuthTime = await Assert.ThrowsAsync<SignInBrowserException>(() => browser.StepUpAsync(new Uri(host.Address!, (string)refused["stepUp"]!), "oidc", Ct));
        Assert.Equal(403, noAuthTime.Status);
        Assert.Contains("no auth_time", noAuthTime.Body, StringComparison.Ordinal);
        setup.Oidc.User = setup.Oidc.User with { Claims = new JsonObject { ["auth_time"] = host.Clock.GetUtcNow().AddDays(-1).ToUnixTimeSeconds() } };
        Assert.Equal(403, (await Assert.ThrowsAsync<SignInBrowserException>(() => browser.StepUpAsync(new Uri(host.Address!, (string)refused["stepUp"]!), "oidc", Ct))).Status);
        setup.Oidc.User = setup.Oidc.User with { Claims = new JsonObject { ["auth_time"] = host.Clock.GetUtcNow().ToUnixTimeSeconds() } };
        await browser.StepUpAsync(new Uri(host.Address!, (string)refused["stepUp"]!), "oidc", Ct);
        (await kari.PostJson($"changesets/{changeset}/approve", new JsonObject { ["contentHash"] = hash })).Expect(HttpStatusCode.OK);
    }
}

public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task An_assistant_requests_a_review_and_the_host_opens_the_approval_page_through_url_elicitation()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Approvals:Clients:0"] = "agent" });
        var host = setup.Host;
        using var browser = new Browser();
        var (tokens, _, _) = await SignInAsync(setup, browser, scope: "content:read content:write content:publish");
        var asked = new List<ModelContextProtocol.Protocol.ElicitRequestParams>();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(host.Address!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + (string)tokens["access_token"]! },
        });
        var options = new McpClientOptions
        {
            Capabilities = new ModelContextProtocol.Protocol.ClientCapabilities
            {
                Elicitation = new ModelContextProtocol.Protocol.ElicitationCapability { Form = new(), Url = new() },
            },
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked.Add(request!);
                    return ValueTask.FromResult(new ModelContextProtocol.Protocol.ElicitResult { Action = "accept" });
                },
            },
        };
        await using var claude = await McpClient.CreateAsync(transport, options, cancellationToken: Ct);
        Assert.Contains("can't approve", claude.ServerInstructions ?? "", StringComparison.Ordinal);
        var created = Structured(await claude.CallToolAsync("create_entry", new Dictionary<string, object?>
        {
            ["type"] = "author", ["fields"] = new Dictionary<string, object?> { ["name"] = "Proposed by Claude" },
        }, cancellationToken: Ct));
        var changeset = (string)created["target"]!["changeset"]!["id"]!;

        // Publishing needs a person's approval here: the host is asked to open the approval page, and the agent is told.
        var refused = await claude.CallToolAsync("publish_changeset", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct);
        Assert.True(refused.IsError);
        var error = JsonNode.Parse(refused.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().First().Text)!["error"]!;
        Assert.Equal("approvalRequired", (string?)error["reason"]);
        var approvalUrl = host.Address!.ToString().TrimEnd('/') + $"/admin/changesets/{changeset}";
        Assert.Equal(approvalUrl, (string?)error["approvalUrl"]);

        // request_review: in review, and the approval page opened for the user through URL elicitation.
        var review = Structured(await claude.CallToolAsync("request_review", new Dictionary<string, object?> { ["changeset"] = changeset, ["comment"] = "Please check" },
            cancellationToken: Ct));
        Assert.Equal("in_review", (string?)review["state"]);
        Assert.Equal(approvalUrl, (string?)review["approvalUrl"]);
        Assert.True((bool)review["approval"]!["elicited"]!);
        Assert.Equal("accept", (string?)review["approval"]!["action"]);
        Assert.All(asked, a => Assert.Equal("url", a.Mode));
        Assert.Equal(approvalUrl, asked.Last().Url);
        Assert.Equal(2, asked.Count);

        // A host without URL elicitation gets the URL in the result.
        await using var plain = await ConnectAsync(setup, (string)tokens["access_token"]!);
        var again = Structured(await plain.CallToolAsync("request_review", new Dictionary<string, object?> { ["changeset"] = changeset }, cancellationToken: Ct));
        Assert.False((bool)again["approval"]!["elicited"]!);
        Assert.Equal(approvalUrl, (string?)again["approval"]!["url"]);
    }
}
