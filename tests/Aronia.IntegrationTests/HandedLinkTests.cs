using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Operations.Tokens;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// Links handed to the person who made them (docs/spec/09-security.md#identity): <c>users.invite</c> and
/// <c>users.recover</c> with <c>delivery: link</c> work without an email sender, for a person only, confirmed first, valid
/// for 24 hours, never kept for a replay, and only for someone holding every permission the address will have; the host's
/// <c>recovery-link</c> command (<see cref="AroniaBootstrap.IssueRecoveryLinkAsync"/>) gets the first administrator in.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static readonly Dictionary<string, string?> NoEmail = new()
    {
        ["Aronia:Email:Sender"] = "none",
        ["Aronia:Access:Grants:first-admin@example.com:Roles:0"] = "admin",
        // Someone who manages users, but holds nothing else.
        ["Aronia:Access:Roles:userManager:0"] = "users.manage",
        ["Aronia:Access:Roles:userManager:1"] = "content.read",
        ["Aronia:Access:Grants:people@example.com:Roles:0"] = "userManager",
    };

    [Fact]
    public async Task An_invitation_link_handed_back_works_without_an_email_sender_is_confirmed_first_and_shown_once()
    {
        await using var setup = await StartAsync(extra: NoEmail);
        var host = setup.Host;
        var baseUrl = host.Address!.ToString().TrimEnd('/');
        var body = new JsonObject { ["email"] = "ola@example.com", ["name"] = "Ola", ["roles"] = new JsonArray("editor"), ["delivery"] = "link" };

        // By email it can't go: there is no sender.
        var email = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com" })).Expect(HttpStatusCode.ServiceUnavailable).Json;
        Assert.Equal("emailUnavailable", (string?)email["reason"]);

        // Handed back, it needs confirming; the dry run shows what it does and carries no link.
        var unconfirmed = (await host.Authoring.PostJson("users", body.DeepClone())).Json;
        Assert.Equal("confirmTokenRequired", (string?)unconfirmed["reason"]);
        var dry = await host.Authoring.PostJson("users?dryRun=true", body.DeepClone());
        dry.Expect(HttpStatusCode.Created);
        Assert.Null(dry.Json["link"]);
        Assert.NotNull(dry.Header("Aronia-Confirm-Token"));

        var made = (await host.Authoring.PostJson("users", body.DeepClone(), r =>
        {
            r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token"));
            r.Headers.Add("Idempotency-Key", "handed-1");
        })).Expect(HttpStatusCode.Created).Json;
        var link = (string)made["link"]!;
        Assert.StartsWith(baseUrl + "/auth/invitation?token=", link, StringComparison.Ordinal);
        Assert.Null(made["sentTo"]);
        Assert.Equal(host.Clock.GetUtcNow().AddHours(24), (DateTimeOffset)made["expiresAt"]!, TimeSpan.FromMilliseconds(1));

        // A retry with the same key answers without the link: it is never kept.
        var replay = (await host.Authoring.PostJson("users", body.DeepClone(), r => r.Headers.Add("Idempotency-Key", "handed-1"))).Json;
        Assert.Equal("ola@example.com", (string?)replay["user"]!["id"]);
        Assert.Null(replay["link"]);
        await using (var connection = new Npgsql.NpgsqlConnection(host.ConnectionString))
        {
            await connection.OpenAsync(Ct);
            await using var command = new Npgsql.NpgsqlCommand("SELECT count(*) FROM aronia.idempotency_keys WHERE result::text LIKE '%/auth/invitation%'", connection);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync(Ct))!);
        }

        // The audit records how it went, without the link.
        var invited = Assert.Single(await EventsAsync(setup, "user.invited"));
        Assert.Equal("link", (string?)invited["payload"]!["delivery"]);
        Assert.DoesNotContain("token=", invited.ToJsonString(), StringComparison.Ordinal);

        // Ola opens it: a passkey, as with an emailed invitation.
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(new Uri(link), cancellationToken: Ct);
        var user = (await host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)user["state"]);

        // It lasts 24 hours.
        var late = (await host.Authoring.PostConfirmed("users", new JsonObject { ["email"] = "nora@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Created).Json;
        host.Clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(1));
        using var tooLate = new SignInBrowser();
        await Assert.ThrowsAnyAsync<Exception>(() => tooLate.RegisterPasskeyAsync(new Uri((string)late["link"]!), cancellationToken: Ct));
    }

    [Fact]
    public async Task A_handed_link_is_for_a_person_holding_everything_the_address_will_have()
    {
        await using var setup = await StartAsync(extra: NoEmail);
        var host = setup.Host;

        // An agent's token (self-reported, so this keeps links out of transcripts; it is no boundary) and a service's are refused.
        var agent = (await host.ExecuteAsync(new CreateToken { Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"] })).Secret;
        using (var asAgent = host.CreateAuthoringClient(agent))
        {
            var refused = (await asAgent.PostConfirmed("users", new JsonObject { ["email"] = "ola@example.com", ["delivery"] = "link" })).Json;
            Assert.Equal("personRequired", (string?)refused["reason"]);
            refused = (await asAgent.PostConfirmed("users/first-admin@example.com/recover", new JsonObject { ["delivery"] = "link" })).Json;
            Assert.Equal("personRequired", (string?)refused["reason"]);
        }
        var service = (await host.Authoring.PostJson("clients", new JsonObject { ["name"] = "Pipeline", ["roles"] = new JsonArray("admin"), ["scopes"] = new JsonArray("admin") }))
            .Expect(HttpStatusCode.Created).Json;
        string serviceToken;
        using (var http = new HttpClient())
        using (var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/oauth/token")))
        {
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials" });
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{(string)service["client"]!["id"]!}:{(string)service["secret"]!}")));
            using var response = await http.SendAsync(request, Ct);
            serviceToken = (string)JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["access_token"]!;
        }
        using (var asService = host.CreateAuthoringClient(serviceToken))
        {
            var refused = (await asService.PostConfirmed("users", new JsonObject { ["email"] = "ola@example.com", ["delivery"] = "link" })).Json;
            Assert.Equal("personRequired", (string?)refused["reason"]);
        }

        // Someone who manages users but isn't an administrator can't take a link for an address configuration makes one,
        // nor a recovery link for a user who holds more than they do; inviting someone new as nothing in particular works.
        var people = await host.Services.IssueUserTokenAsync("people@example.com", "People", ["admin"], Ct);
        using var asPeople = host.CreateAuthoringClient(people);
        var beyond = (await asPeople.PostConfirmed("users", new JsonObject { ["email"] = "First-Admin@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Forbidden).Json;
        Assert.Equal("missingPermission", (string?)beyond["reason"]);
        beyond = (await asPeople.PostConfirmed("users/first-admin@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.Forbidden).Json;
        Assert.Equal("missingPermission", (string?)beyond["reason"]);
        (await asPeople.PostConfirmed("users", new JsonObject { ["email"] = "ola@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.GetJson("users/first-admin@example.com")).Status);
    }

    [Fact]
    public async Task A_recovery_link_gets_a_locked_out_user_or_the_first_administrator_a_new_passkey()
    {
        await using var setup = await StartAsync(extra: NoEmail);
        var host = setup.Host;

        // Ola joins through a handed invitation, then loses her passkey: the administrator makes her a recovery link.
        using var laptop = new SignInBrowser();
        await laptop.RegisterPasskeyAsync(new Uri((string)(await host.Authoring.PostConfirmed("users", new JsonObject
        {
            ["email"] = "ola@example.com", ["roles"] = new JsonArray("editor"), ["delivery"] = "link",
        })).Expect(HttpStatusCode.Created).Json["link"]!), cancellationToken: Ct);

        Assert.Equal("emailUnavailable", (string?)(await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.ServiceUnavailable).Json["reason"]);
        Assert.Equal("confirmTokenRequired", (string?)(await host.Authoring.PostJson("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Json["reason"]);
        var made = (await host.Authoring.PostConfirmed("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.OK).Json;
        var link = (string)made["link"]!;
        Assert.Contains("/auth/recovery?token=", link, StringComparison.Ordinal);
        Assert.Equal(host.Clock.GetUtcNow().AddHours(24), (DateTimeOffset)made["expiresAt"]!, TimeSpan.FromMilliseconds(1));
        // A link someone else made replaces Ola's other passkeys whatever the page is sent (never one beside hers, unnoticed).
        using var phone = new SignInBrowser();
        await phone.RegisterPasskeyAsync(new Uri(link), revokeOthers: false, cancellationToken: Ct);
        var ola = (await host.Authoring.GetJson("users/ola@example.com")).Json;
        Assert.Equal(1, (int)ola["signIn"]!["passkeys"]!);
        await Assert.ThrowsAsync<SignInBrowserException>(() => PasskeySignInAsync(setup, laptop));
        await PasskeySignInAsync(setup, phone);
        var recovered = Assert.Single(await EventsAsync(setup, "user.recoveryLinkMade"));
        Assert.Equal("link", (string?)recovered["payload"]!["delivery"]);
        Assert.Single(await EventsAsync(setup, "user.recovered"));

        // An invited user's pending invitation goes when a recovery link is made for them.
        var nora = (string)(await host.Authoring.PostConfirmed("users", new JsonObject { ["email"] = "nora@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Created).Json["link"]!;
        (await host.Authoring.PostConfirmed("users/nora@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.OK);
        using (var stale = new SignInBrowser())
        {
            await Assert.ThrowsAnyAsync<Exception>(() => stale.RegisterPasskeyAsync(new Uri(nora), cancellationToken: Ct));
        }

        // Nobody else: an unknown address, a disabled user.
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.PostConfirmed("users/nobody@example.com/recover", new JsonObject { ["delivery"] = "link" })).Status);
        (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Authoring.PostConfirmed("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Status);

        // The host's recovery-link command: the first administrator, granted in configuration, gets a user and a passkey.
        // Outside development the link's base is Aronia:Identity:Issuer (required there); a development host without one takes
        // it from the request, so this one is given a request on its own address, as if the command ran inside it.
        var accessor = host.Services.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>();
        accessor.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = host.Services, Request = { Scheme = host.Address!.Scheme, Host = new Microsoft.AspNetCore.Http.HostString(host.Address.Authority) } };
        var (first, expires) = await host.Services.IssueRecoveryLinkAsync("First-Admin@example.com", Ct);
        accessor.HttpContext = null;
        Assert.Equal(host.Clock.GetUtcNow().AddHours(24), expires, TimeSpan.FromMilliseconds(1));
        using var admin = new SignInBrowser();
        await admin.RegisterPasskeyAsync(new Uri(first), cancellationToken: Ct);
        var firstAdmin = (await host.Authoring.GetJson("users/first-admin@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)firstAdmin["state"]);
        Assert.Equal("configuration", (string?)firstAdmin["roles"]![0]!["source"]);
    }
}
