using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Email;
using Aronia.Identity;
using Aronia.Mcp;
using Aronia.Operations.Users;
using Aronia.Storage;
using Aronia.TestModel;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// M8-A's done-when (docs/spec/12-roadmap.md): a person is invited by email, registers a passkey (the real WebAuthn
/// ceremony, answered by a software authenticator), signs in with it and connects an MCP host and the CLI through the
/// OAuth flow as themselves; a second identity provider works beside the first with role mapping and just-in-time
/// provisioning; recovery works; users and roles operations work with their permissions.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static DevelopmentEmailSender Mail(Setup setup) => setup.Host.Services.GetRequiredService<DevelopmentEmailSender>();

    private static Uri LinkIn(EmailMessage message, string page) =>
        Regex.Match(message.Text, $@"https?://\S+/auth/{page}\?token=\S+") is { Success: true } m ? new Uri(m.Value) : throw new InvalidOperationException($"No {page} link in: {message.Text}");

    private static EmailMessage LastTo(Setup setup, string address) => Mail(setup).Sent.Last(m => m.To == address);

    private static async Task<JsonObject> InviteAsync(Setup setup, string email, string name, params string[] roles)
    {
        var invited = (await setup.Host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = email,
            ["name"] = name,
            ["roles"] = new JsonArray([.. roles.Select(r => (JsonNode)r)]),
        })).Expect(HttpStatusCode.Created).Json;
        // The invitation's email (and its link) is made and sent by the queued job after the operation commits.
        await setup.Host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        return invited;
    }

    /// <summary>The OAuth authorization code flow for <paramref name="setup"/>'s MCP client, signing in with the browser's passkey.</summary>
    private static async Task<JsonObject> PasskeySignInAsync(Setup setup, SignInBrowser browser, string scope = "content:read content:write")
    {
        var (url, verifier, state) = AuthorizeUrl(setup, scope: scope);
        var back = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), cancellationToken: Ct);
        Assert.Equal(state, Param(back, "state"));
        var (status, body) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, body.ToJsonString());
        return body;
    }

    /// <summary>The events of a type as stored (type, actor, payload), oldest first.</summary>
    private static async Task<List<JsonObject>> EventsAsync(Setup setup, string? type = null)
    {
        await using var connection = await TestDb.OpenAsync(setup.Host);
        await using var command = connection.Command("SELECT type, actor::text, payload::text FROM aronia.events WHERE $1 = '' OR type = $1 ORDER BY position", type ?? "");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var events = new List<JsonObject>();
        while (await reader.ReadAsync(Ct))
        {
            events.Add(new JsonObject { ["type"] = reader.GetString(0), ["actor"] = JsonNode.Parse(reader.GetString(1)), ["payload"] = JsonNode.Parse(reader.GetString(2)) });
        }
        return events;
    }

    /// <summary>Asks for a recovery link on the recovery page, then runs the job that sends it (unless <paramref name="runJob"/> is false).</summary>
    private static async Task<string> RequestRecoveryAsync(Setup setup, string address, HttpStatusCode expected = HttpStatusCode.OK, bool runJob = true)
    {
        var host = setup.Host;
        using var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(host.Address!, "/auth/recover"), cancellationToken: Ct);
        var csrf = Regex.Match(browser.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value;
        using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = browser.Cookies, UseCookies = true, AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/auth/recover"))
        {
            Content = new FormUrlEncodedContent([KeyValuePair.Create("csrf", csrf), KeyValuePair.Create("email", address)]),
        };
        request.Headers.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
        using var response = await http.SendAsync(request, Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, html);
        if (runJob)
        {
            await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        }
        return html;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_page_after_a_first_sign_in_opens_the_admin_and_folds_the_rest_away(bool admin, bool mcp)
    {
        await using var setup = await StartAsync(configure: c =>
        {
            if (admin)
            {
                c.AddAdmin();
            }
            if (mcp)
            {
                c.AddMcp();
            }
        });
        await InviteAsync(setup, "ingrid@example.com", "Ingrid", "editor");
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ingrid@example.com"), "invitation"), cancellationToken: Ct);
        var html = browser.Html!;
        if (admin)
        {
            Assert.Matches("<a class=\"button primary\" href=\"/admin/\">Open the editor</a>.*<details>.*aronia login --env", html);
            Assert.DoesNotContain("close this tab", html, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("/admin", html, StringComparison.Ordinal);
            Assert.DoesNotContain("<details>", html, StringComparison.Ordinal);
            Assert.Contains("close this tab", html, StringComparison.Ordinal);
        }
        Assert.Equal(mcp, html.Contains("/mcp</span>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invited_person_registers_a_passkey_signs_in_with_it_and_connects_an_mcp_host_and_the_cli()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var baseUrl = host.Address!.ToString().TrimEnd('/');

        // The administrator (here the local developer) invites Ola as an editor: an email with a single-use link.
        var invited = await InviteAsync(setup, "Ola@Example.com", "Ola Nordmann", "editor");
        Assert.Equal("ola@example.com", (string?)invited["user"]!["id"]);
        Assert.Equal("invited", (string?)invited["user"]!["state"]);
        Assert.NotNull(invited["expiresAt"]);
        var email = LastTo(setup, "ola@example.com");
        Assert.Contains("invited you", email.Text, StringComparison.Ordinal);
        var link = LinkIn(email, "invitation");
        Assert.StartsWith(baseUrl + "/auth/invitation?token=", link.ToString(), StringComparison.Ordinal);

        // Ola opens it and registers a passkey: the real WebAuthn ceremony, answered by a software authenticator.
        using var browser = new SignInBrowser();
        var done = await browser.RegisterPasskeyAsync(link, cancellationToken: Ct);
        Assert.Equal("/auth/done", done.AbsolutePath);
        Assert.Contains("ola@example.com", browser.Html, StringComparison.Ordinal);
        Assert.Equal(new Uri(baseUrl).Host, browser.Passkey.RelyingParty);
        var user = (await host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)user["state"]);
        Assert.Equal(1, (int)user["signIn"]!["passkeys"]!);
        Assert.Contains(user["roles"]!.AsArray(), r => (string?)r!["role"] == "editor" && (string?)r["source"] == "assigned");
        Assert.Single(await EventsAsync(setup, "user.invited"));
        Assert.Single(await EventsAsync(setup, "user.joined"));

        // The link works once.
        using (var again = await browser.GetAsync(link, Ct))
        {
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
            Assert.Contains("used already", await again.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }

        // An MCP host connects as Ola: the sign-in page takes the passkey, the consent page offers what an editor may do.
        var tokens = await PasskeySignInAsync(setup, browser, "content:read content:write content:publish");
        Assert.Contains("content:publish", (string?)tokens["scope"], StringComparison.Ordinal);
        await using (var claude = await ConnectAsync(setup, (string)tokens["access_token"]!))
        {
            var me = Structured(await claude.CallToolAsync("whoami", cancellationToken: Ct));
            Assert.Equal("ola@example.com", (string?)me["actor"]!["id"]);
            Assert.True((bool?)me["actor"]!["agent"]);
        }

        // The CLI signs in the same way as its first-party client (a loopback redirect, the Authoring API), as Ola herself.
        var cli = baseUrl + "/oauth/clients/aronia-cli";
        var verifier = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var challenge = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var redirect = "http://127.0.0.1:49152/callback";
        var authorize = new Uri($"{baseUrl}/oauth/authorize?response_type=code&client_id={Uri.EscapeDataString(cli)}&redirect_uri={Uri.EscapeDataString(redirect)}" +
            $"&scope={Uri.EscapeDataString("content:read content:write admin")}&state=s1&code_challenge={challenge}&code_challenge_method=S256");
        var back = await browser.AuthorizeAsync(authorize, new Uri(redirect), cancellationToken: Ct);
        // An editor isn't offered admin: their grants don't go beyond content.
        Assert.DoesNotContain("value=\"admin\"", browser.Html, StringComparison.Ordinal);
        var (status, cliTokens) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = redirect, ["client_id"] = cli, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, cliTokens.ToJsonString());
        Assert.DoesNotContain("admin", (string?)cliTokens["scope"], StringComparison.Ordinal);
        using (var asOla = host.CreateAuthoringClient((string)cliTokens["access_token"]!))
        {
            var meta = (await asOla.GetJson("meta")).Expect(HttpStatusCode.OK).Json;
            Assert.Equal("ola@example.com", (string?)meta["actor"]!["id"]);
            Assert.Equal("aronia-cli", (string?)meta["actor"]!["client"]);
            Assert.False((bool?)meta["actor"]!["agent"]);
            // Editors manage no users.
            Assert.Equal(HttpStatusCode.Forbidden, (await asOla.GetJson("users")).Status);
        }
    }

    [Theory]
    [InlineData("Ola\nNordmann")]
    [InlineData("Ola\u2028Nordmann")]
    [InlineData("Ola\u2029Nordmann")]
    public async Task An_invitation_to_a_user_whose_name_has_a_line_break_is_sent(string name)
    {
        await using var setup = await StartAsync();
        await InviteAsync(setup, "ola@example.com", name, "editor");
        var email = LastTo(setup, "ola@example.com");
        Assert.Equal("Ola Nordmann", email.ToName);
        Assert.Contains("Ola Nordmann", email.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_passkey_answer_is_used_once_and_a_disabled_user_signs_in_nowhere()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        var tokens = await PasskeySignInAsync(setup, browser);
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)tokens["access_token"]!));

        // A replayed answer: the ceremony it answered is gone.
        var (url, _, _) = AuthorizeUrl(setup);
        await browser.FollowAsync(url, cancellationToken: Ct);
        var page = browser.Html!;
        var fields = new JsonObject
        {
            ["request"] = Regex.Match(page, "name=\"request\" value=\"([^\"]+)\"").Groups[1].Value,
            ["csrf"] = WebUtility.HtmlDecode(Regex.Match(page, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value),
        };
        using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = browser.Cookies, UseCookies = true });
        async Task<(HttpStatusCode Status, JsonObject Body)> PostAsync(string path, JsonObject body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, path)) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
            using var response = await http.SendAsync(request, Ct);
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!.AsObject());
        }
        var options = await PostAsync("/oauth/signin/passkey/options", fields);
        Assert.Equal(HttpStatusCode.OK, options.Status);
        var answer = (JsonObject)fields.DeepClone();
        answer["credential"] = browser.Passkey.Get(options.Body["options"]!.ToJsonString(), host.Address!.GetLeftPart(UriPartial.Authority));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync("/oauth/signin/passkey", answer)).Status);
        var replay = await PostAsync("/oauth/signin/passkey", answer);
        Assert.Equal(HttpStatusCode.BadRequest, replay.Status);

        // An answer from another origin is refused.
        var options2 = await PostAsync("/oauth/signin/passkey/options", fields);
        var foreign = (JsonObject)fields.DeepClone();
        foreign["credential"] = browser.Passkey.Get(options2.Body["options"]!.ToJsonString(), "https://evil.example.net");
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("/oauth/signin/passkey", foreign)).Status);

        // Disabled: the tokens and connections stop at once, and the passkey signs in nowhere.
        var disabled = (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK).Json;
        Assert.True((int)disabled["connections"]! >= 1);
        Assert.Equal("disabled", (string?)disabled["user"]!["state"]);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => PasskeySignInAsync(setup, browser));
        Assert.Equal(403, refused.Status);
        // Enabled again, the passkey works again (old tokens stay revoked).
        (await host.Authoring.PostJson("users/ola@example.com/enable")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        var fresh = await PasskeySignInAsync(setup, browser);
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)fresh["access_token"]!));
    }

    [Fact]
    public async Task A_second_identity_provider_signs_in_beside_the_first_with_role_mapping_and_provisioning()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var partners = await FakeOidcProvider.StartAsync();
        var extra = new Dictionary<string, string?>(corp.ProviderConfiguration("corp"))
        {
            ["Aronia:Identity:Providers:corp:DisplayName"] = "Corp SSO",
            ["Aronia:Identity:Providers:corp:RoleClaim"] = "groups",
            ["Aronia:Identity:Providers:corp:RoleMappings:cms-editors:0"] = "editor",
            ["Aronia:Identity:Providers:corp:RoleMappings:cms-viewers:0"] = "viewer",
        };
        foreach (var (key, value) in partners.ProviderConfiguration("partners"))
        {
            extra[key] = value;
        }
        extra["Aronia:Identity:Providers:partners:Provisioning"] = "false";
        await using var setup = await StartAsync(extra: extra);
        corp.Now = partners.Now = () => setup.Host.Clock.GetUtcNow();
        var host = setup.Host;

        // The first provider still works as before (Aronia:Identity:Oidc, grants in configuration).
        using (var first = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeUrl(setup);
            await first.AuthorizeAsync(url, new Uri(setup.RedirectUri), provider: "oidc", cancellationToken: Ct);
            Assert.Equal(1, setup.Oidc.SignIns);
        }

        // Nina signs in through the second, mapped to editor by her group, provisioned at her first sign-in.
        corp.User = new FakeOidcUser("nina-77", "nina@corp.example.com", "Nina") { Claims = new JsonObject { ["groups"] = new JsonArray("cms-editors", "staff") } };
        using var browser = new SignInBrowser();
        var (authorize, verifier, _) = AuthorizeUrl(setup, scope: "content:read content:write");
        await browser.FollowAsync(authorize, cancellationToken: Ct);
        Assert.Contains("Sign in with Corp SSO", browser.Html, StringComparison.Ordinal);
        Assert.Contains("data-provider=\"oidc\"", browser.Html, StringComparison.Ordinal);
        Assert.Contains("Sign in with a passkey", browser.Html, StringComparison.Ordinal);
        await browser.SignInAsync("corp", cancellationToken: Ct);
        Assert.Contains("value=\"content:write\"", browser.Html, StringComparison.Ordinal);
        var back = await browser.ConsentAsync(cancellationToken: Ct);
        var (status, tokens) = await TokenAsync(setup, new()
        {
            ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
        });
        Assert.True(status == HttpStatusCode.OK, tokens.ToJsonString());
        Assert.Equal(1, corp.SignIns);
        var nina = (await host.Authoring.GetJson("users/nina@corp.example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)nina["state"]);
        Assert.Equal("editor", (string?)nina["roles"]![0]!["role"]);
        Assert.Equal("provider:corp", (string?)nina["roles"]![0]!["source"]);
        Assert.Equal(corp.Authority, (string?)nina["signIn"]!["providers"]![0]);
        // M15-B2: the provider by its configured display name, for the sign-in method and the role's source alike.
        Assert.Equal("Corp SSO", (string?)nina["signIn"]!["providerNames"]![0]);
        Assert.Equal("Corp SSO", (string?)nina["roles"]![0]!["sourceName"]);
        Assert.Contains(await EventsAsync(setup, "user.provisioned"), e => (string?)e["payload"]!["user"] == "nina@corp.example.com" && (string?)e["payload"]!["provider"] == "corp");

        // Out of the group: her next sign-in through it takes the role away, and with it any access.
        corp.User = corp.User with { Claims = new JsonObject { ["groups"] = new JsonArray("staff") } };
        using (var again = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeUrl(setup);
            await again.FollowAsync(url, cancellationToken: Ct);
            await again.SignInAsync("corp", cancellationToken: Ct);
            Assert.Contains("has no role here", again.Html, StringComparison.Ordinal);
        }
        nina = (await host.Authoring.GetJson("users/nina@corp.example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Empty(nina["roles"]!.AsArray());
        Assert.Equal(2, (await EventsAsync(setup, "user.rolesChanged")).Count);

        // A provider without provisioning signs in only people who are users already: a stranger is refused...
        partners.User = new FakeOidcUser("p-1", "pat@partner.example.org", "Pat");
        using (var stranger = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeUrl(setup);
            await stranger.FollowAsync(url, cancellationToken: Ct);
            var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => stranger.SignInAsync("partners", cancellationToken: Ct));
            Assert.Equal(403, refused.Status);
            Assert.Contains("invitation", refused.Body, StringComparison.Ordinal);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.GetJson("users/pat@partner.example.org")).Status);
        // ...and an invited one (by the provider's verified email) is let in, as the invited user.
        await InviteAsync(setup, "pat@partner.example.org", "Pat", "author");
        using (var invitee = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeUrl(setup);
            await invitee.FollowAsync(url, cancellationToken: Ct);
            await invitee.SignInAsync("partners", cancellationToken: Ct);
            Assert.Contains("value=\"content:write\"", invitee.Html, StringComparison.Ordinal);
        }
        var pat = (await host.Authoring.GetJson("users/pat@partner.example.org")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("active", (string?)pat["state"]);
        Assert.Equal(partners.Authority, (string?)pat["signIn"]!["providers"]![0]);

        // A subject shaped like an address, without a verified email, never signs in as the user that address is.
        corp.User = new FakeOidcUser("nina@corp.example.com", "nina@corp.example.com", "Not Nina", EmailVerified: false);
        using (var impostor = new SignInBrowser())
        {
            var (url, _, _) = AuthorizeUrl(setup);
            await impostor.FollowAsync(url, cancellationToken: Ct);
            var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => impostor.SignInAsync("corp", cancellationToken: Ct));
            Assert.Equal(403, refused.Status);
        }
    }

    [Fact]
    public async Task A_subject_at_another_provider_never_signs_in_as_a_user_it_isnt_linked_to()
    {
        await using var corp = await FakeOidcProvider.StartAsync();
        await using var partners = await FakeOidcProvider.StartAsync();
        await using var guests = await FakeOidcProvider.StartAsync();
        var extra = new Dictionary<string, string?>();
        foreach (var (name, provider) in new[] { ("corp", corp), ("partners", partners), ("guests", guests) })
        {
            foreach (var (key, value) in provider.ProviderConfiguration(name))
            {
                extra[key] = value;
            }
        }
        extra["Aronia:Identity:Providers:partners:Provisioning"] = "false";
        await using var setup = await StartAsync(extra: extra);
        corp.Now = partners.Now = guests.Now = () => setup.Host.Clock.GetUtcNow();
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

        // Corp provisions user 1001 by its subject (no verified email), who is then made an administrator.
        corp.User = new FakeOidcUser("1001", null, "Corp Admin", EmailVerified: null);
        Assert.Null(await SignInThroughAsync("corp"));
        (await host.Authoring.PutJson("users/1001/roles", new JsonObject { ["roles"] = new JsonArray("admin") })).Expect(HttpStatusCode.OK);

        // The same subject at a provider without provisioning is nobody here: refused, not signed in as 1001.
        partners.User = new FakeOidcUser("1001", null, "Mallory", EmailVerified: null);
        var refused = await SignInThroughAsync("partners");
        Assert.Equal(403, refused?.Status);
        Assert.Contains("invitation", refused!.Body, StringComparison.Ordinal);

        // At a provider with provisioning, the id is taken by a user it isn't linked to: refused too.
        guests.User = new FakeOidcUser("1001", "mallory@guest.example.net", "Mallory", EmailVerified: false);
        Assert.Equal(403, (await SignInThroughAsync("guests"))?.Status);

        // 1001 is untouched: still Corp's only, with Corp's name.
        var user = (await host.Authoring.GetJson("users/1001")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("Corp Admin", (string?)user["name"]);
        Assert.Null((string?)user["email"]);
        Assert.Equal(corp.Authority, (string?)Assert.Single(user["signIn"]!["providers"]!.AsArray()));

        // An email-shaped subject without a verified email never becomes a user either, even with provisioning.
        guests.User = new FakeOidcUser("ceo@example.com", "ceo@example.com", "Not the CEO", EmailVerified: false);
        Assert.Equal(403, (await SignInThroughAsync("guests"))?.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.GetJson("users/ceo@example.com")).Status);

        // Corp's own sign-in still finds its user.
        Assert.Null(await SignInThroughAsync("corp"));
        Assert.Single(await EventsAsync(setup, "user.provisioned"));
    }

    [Fact]
    public async Task Recovery_adds_a_passkey_and_revokes_the_others_only_when_asked()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:first-admin@example.com:Roles:0"] = "admin" });
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var laptop = new SignInBrowser();
        await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        var tokens = await PasskeySignInAsync(setup, laptop);

        Task<string> RecoverAsync(string address, HttpStatusCode expected = HttpStatusCode.OK) => RequestRecoveryAsync(setup, address, expected);

        // Whether or not the address is a user, the page says the same; only a user gets mail.
        var sent = Mail(setup).Sent.Count;
        Assert.Contains("a link is on its way", await RecoverAsync("nobody@example.com"), StringComparison.Ordinal);
        Assert.Equal(sent, Mail(setup).Sent.Count);
        Assert.Contains("a link is on its way", await RecoverAsync("ola@example.com"), StringComparison.Ordinal);
        var recovery = LinkIn(LastTo(setup, "ola@example.com"), "recovery");

        // A new passkey on another device; the old one, the tokens and the connection keep working (nothing silently revoked).
        using var phone = new SignInBrowser();
        await phone.RegisterPasskeyAsync(recovery, cancellationToken: Ct);
        Assert.Contains("still work", LastTo(setup, "ola@example.com").Text, StringComparison.Ordinal);
        Assert.Equal(2, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
        Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        await PasskeySignInAsync(setup, laptop);

        // Asked to, a recovery removes the other passkeys and revokes the tokens, connections and other sessions.
        await RecoverAsync("ola@example.com");
        using var tablet = new SignInBrowser();
        var again = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        // The host last saw a restored database, which another replica has adopted since: she is told all the same.
        var name = await Database.ScalarTextAsync(host, "SELECT name FROM aronia.environment");
        await Database.ExecuteAsync(host, "UPDATE aronia.environment SET name = 'elsewhere'");
        Assert.Equal("restored", (string?)(await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json["restored"]);
        await Database.ExecuteAsync(host, "UPDATE aronia.environment SET name = $1", name!);
        var told = Mail(setup).Sent.Count;
        await tablet.RegisterPasskeyAsync(again, revokeOthers: true, cancellationToken: Ct);
        Assert.Equal(told + 1, Mail(setup).Sent.Count);
        Assert.Contains("were removed", LastTo(setup, "ola@example.com").Text, StringComparison.Ordinal);
        Assert.Equal(1, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
        Assert.Equal(HttpStatusCode.Unauthorized, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        await Assert.ThrowsAsync<SignInBrowserException>(() => PasskeySignInAsync(setup, laptop));
        await PasskeySignInAsync(setup, tablet);
        var recovered = await EventsAsync(setup, "user.recovered");
        Assert.Equal(2, recovered.Count);
        Assert.Contains(recovered, e => (bool?)e["payload"]!["revokedOthers"] == true);

        // Throttles: per address (three an hour; more requests send nothing, and say the same), per IP (refused).
        await RecoverAsync("ola@example.com");
        var before = Mail(setup).Sent.Count(m => m.To == "ola@example.com");
        await RecoverAsync("ola@example.com");
        Assert.Equal(before, Mail(setup).Sent.Count(m => m.To == "ola@example.com"));
        for (var i = 0; i < 5; i++)
        {
            await RecoverAsync($"someone{i}@example.com");
        }
        Assert.Contains("Too many", await RecoverAsync("ola@example.com", (HttpStatusCode)429), StringComparison.Ordinal);

        // The first administrator of an installation: an address with a role in configuration sets up a passkey by recovery.
        setup.Host.Clock.Advance(TimeSpan.FromHours(2));
        await RecoverAsync("first-admin@example.com");
        using var admin = new SignInBrowser();
        await admin.RegisterPasskeyAsync(LinkIn(LastTo(setup, "first-admin@example.com"), "recovery"), cancellationToken: Ct);
        var first = (await host.Authoring.GetJson("users/first-admin@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("configuration", (string?)first["roles"]![0]!["source"]);
        Assert.Equal("active", (string?)first["state"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_is_refused_for_users_linked_to_an_identity_provider_unless_allowed(bool allowLinked)
    {
        // The provider links by email (an organisation's own directory), so a passkey user's verified address links them to it.
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Recovery:AllowLinkedUsers"] = allowLinked ? "true" : "false",
            ["Aronia:Identity:Oidc:LinkByEmail"] = "true",
        });
        var host = setup.Host;

        // Kari signs in through the identity provider: her verified email keys her user, linked to it from then on.
        using (var browser = new Browser())
        {
            await SignInAsync(setup, browser);
        }
        Assert.Single((await host.Authoring.GetJson("users/kari@example.com")).Expect(HttpStatusCode.OK).Json["signIn"]!["providers"]!.AsArray());

        // Her recovery request is answered as a stranger's is; by default no link goes out (the provider decides who she is).
        var sent = Mail(setup).Sent.Count;
        Assert.Contains("a link is on its way", await RequestRecoveryAsync(setup, "nobody@example.com"), StringComparison.Ordinal);
        Assert.Contains("a link is on its way", await RequestRecoveryAsync(setup, "kari@example.com"), StringComparison.Ordinal);
        if (allowLinked)
        {
            using var phone = new SignInBrowser();
            await phone.RegisterPasskeyAsync(LinkIn(LastTo(setup, "kari@example.com"), "recovery"), cancellationToken: Ct);
            Assert.Equal(1, (int)(await host.Authoring.GetJson("users/kari@example.com")).Json["signIn"]!["passkeys"]!);
        }
        else
        {
            Assert.Equal(sent, Mail(setup).Sent.Count);
            Assert.Equal(0, (int)(await host.Authoring.GetJson("users/kari@example.com")).Json["signIn"]!["passkeys"]!);
        }

        // A recovery link sent before the user was linked to a provider stops working once they are (by default).
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using (var laptop = new SignInBrowser())
        {
            await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        }
        await RequestRecoveryAsync(setup, "ola@example.com");
        var link = LinkIn(LastTo(setup, "ola@example.com"), "recovery");
        setup.Oidc.User = new FakeOidcUser("ola-1", "ola@example.com", "Ola");
        using (var browser = new Browser())
        {
            await SignInAsync(setup, browser);
        }
        using var tablet = new SignInBrowser();
        if (allowLinked)
        {
            await tablet.RegisterPasskeyAsync(link, cancellationToken: Ct);
            Assert.Equal(2, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<SignInBrowserException>(() => tablet.RegisterPasskeyAsync(link, cancellationToken: Ct));
            Assert.Equal(400, refused.Status);
            Assert.Contains("identity provider", refused.Body, StringComparison.Ordinal);
            Assert.Equal(1, (int)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["passkeys"]!);
        }
    }

    /// <summary>An email sender that fails while <see cref="Fail"/> is set, and otherwise hands the message to the development sender.</summary>
    private sealed class FlakyEmailSender(DevelopmentEmailSender inner) : IEmailSender
    {
        public volatile bool Fail;

        public ValueTask SendAsync(EmailMessage message, CancellationToken cancellationToken) =>
            Fail ? throw new IOException("The mail server is away.") : inner.SendAsync(message, cancellationToken);
    }

    [Fact]
    public async Task A_recovery_request_sends_nothing_itself_so_a_mail_failure_says_nothing_about_the_address()
    {
        await using var setup = await StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<IEmailSender>(sp => new FlakyEmailSender(sp.GetRequiredService<DevelopmentEmailSender>()));
            cms.AddMcp();
        });
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using (var laptop = new SignInBrowser())
        {
            await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        }

        // The mail server is away: a user's request and a stranger's get the same answer, and neither sent anything.
        var flaky = (FlakyEmailSender)host.Services.GetRequiredService<IEmailSender>();
        flaky.Fail = true;
        var sent = Mail(setup).Sent.Count;
        Assert.Contains("a link is on its way", await RequestRecoveryAsync(setup, "ola@example.com", runJob: false), StringComparison.Ordinal);
        Assert.Contains("a link is on its way", await RequestRecoveryAsync(setup, "nobody@example.com", runJob: false), StringComparison.Ordinal);
        Assert.Equal(sent, Mail(setup).Sent.Count);

        // The job sends the links outside the request: the failure is its run's (logged), not the person's answer.
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        var failedRun = Assert.Single((await host.Authoring.GetJson("jobs/users.recovery")).Expect(HttpStatusCode.OK).Json["runs"]!.AsArray(),
            r => (string?)r!["state"] == "failed")!;
        Assert.Equal("code", (string?)failedRun["trigger"]);
        Assert.Contains("1 email(s)", (string?)failedRun["error"], StringComparison.Ordinal);

        // Back up, a new request gets its link.
        flaky.Fail = false;
        await RequestRecoveryAsync(setup, "ola@example.com");
        Assert.Contains("/auth/recovery?token=", LastTo(setup, "ola@example.com").Text, StringComparison.Ordinal);
        var runs = (await host.Authoring.GetJson("jobs/users.recovery")).Expect(HttpStatusCode.OK).Json["runs"]!.AsArray();
        Assert.Contains(runs, r => (string?)r!["state"] == "succeeded" && (int?)r["result"]?["sent"] == 1);
    }



    [Fact]
    public async Task Invitation_and_recovery_emails_are_unavailable_when_jobs_are_off()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Jobs:Enabled"] = "false" });
        var host = setup.Host;
        var invite = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com" }))
            .Expect(HttpStatusCode.ServiceUnavailable).Json;
        Assert.Equal("emailUnavailable", (string?)invite["reason"]);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.GetJson("users/ola@example.com")).Status);

        // A handed link makes no email and still works; a recovery link by email is refused.
        (await host.Authoring.PostConfirmed("users", new JsonObject { ["email"] = "ola@example.com", ["delivery"] = "link" })).Expect(HttpStatusCode.Created);
        var recover = (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.ServiceUnavailable).Json;
        Assert.Equal("emailUnavailable", (string?)recover["reason"]);
    }

    [Fact]
    public async Task Invitations_and_administrator_recovery_emails_are_queued_and_a_mail_failure_is_the_jobs_run()
    {
        await using var setup = await StartAsync(configure: cms =>
        {
            cms.Services.AddSingleton<IEmailSender>(sp => new FlakyEmailSender(sp.GetRequiredService<DevelopmentEmailSender>()));
            cms.AddMcp();
        });
        var host = setup.Host;
        var scheduler = host.Services.GetRequiredService<Jobs.JobScheduler>();
        var flaky = (FlakyEmailSender)host.Services.GetRequiredService<IEmailSender>();
        flaky.Fail = true;
        var sent = Mail(setup).Sent.Count;

        // The invitation commits and its link is made by the job; the mail server's failure is the job run's, not the call's.
        var invited = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["name"] = "Ola", ["roles"] = new JsonArray("editor") }))
            .Expect(HttpStatusCode.Created).Json;
        Assert.NotNull(invited["expiresAt"]);
        Assert.Equal(sent, Mail(setup).Sent.Count);
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(sent, Mail(setup).Sent.Count);
        var failed = Assert.Single((await host.Authoring.GetJson("jobs/users.recovery")).Expect(HttpStatusCode.OK).Json["runs"]!.AsArray(),
            r => (string?)r!["state"] == "failed")!;
        Assert.Contains("1 email(s)", (string?)failed["error"], StringComparison.Ordinal);
        Assert.NotNull((await host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json["invitationExpiresAt"]);

        // With the mail server back, inviting again (replacing the pending link) queues a new email and a new link.
        flaky.Fail = false;
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["name"] = "Ola", ["roles"] = new JsonArray("editor") }))
            .Expect(HttpStatusCode.Created);
        Assert.Equal(sent, Mail(setup).Sent.Count);
        await scheduler.RunPendingAsync(Ct);
        var invitation = LastTo(setup, "ola@example.com");
        Assert.StartsWith("You're invited to ", invitation.Subject, StringComparison.Ordinal);
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(LinkIn(invitation, "invitation"), cancellationToken: Ct);

        // An administrator's recovery link goes out from the same queue, after the link and operation commit.
        var before = Mail(setup).Sent.Count;
        var recovery = (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.OK).Json;
        Assert.NotNull(recovery["expiresAt"]);
        Assert.Equal(before, Mail(setup).Sent.Count);
        await scheduler.RunPendingAsync(Ct);
        Assert.Contains("/auth/recovery?token=", LastTo(setup, "ola@example.com").Text, StringComparison.Ordinal);
    }


    [Fact]
    public async Task Handed_or_repeated_administrator_recovery_links_replace_queued_recovery_emails()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var scheduler = host.Services.GetRequiredService<Jobs.JobScheduler>();
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using (var laptop = new SignInBrowser())
        {
            await laptop.RegisterPasskeyAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        }

        // An email recovery link is queued, then replaced by a handed recovery link before the job runs: no email goes out
        // and the handed link is still the one that works.
        var sent = Mail(setup).Sent.Count;
        (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.OK);
        var handed = (await host.Authoring.PostConfirmed("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.OK).Json;
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(sent, Mail(setup).Sent.Count);
        using (var phone = new SignInBrowser())
        {
            await phone.RegisterPasskeyAsync(new Uri((string)handed["link"]!), cancellationToken: Ct);
            await PasskeySignInAsync(setup, phone);
        }

        // Two recovery emails asked for before the job runs: the second replaces the first, so one email and one link go out.
        var before = Mail(setup).Sent.Count;
        (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("users/ola@example.com/recover")).Expect(HttpStatusCode.OK);
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(before + 1, Mail(setup).Sent.Count);
        Assert.Contains("/auth/recovery?token=", LastTo(setup, "ola@example.com").Text, StringComparison.Ordinal);
        Assert.Equal(1, await Database.ScalarAsync(host,
            "SELECT count(*) FROM aronia.user_links WHERE user_id = 'ola@example.com' AND kind = 'recovery' AND used_at IS NULL"));
    }

    [Fact]
    public async Task Disabling_deleting_or_revoking_an_invitation_cancels_queued_account_emails()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        var scheduler = host.Services.GetRequiredService<Jobs.JobScheduler>();
        JsonObject Invite(string email) => new() { ["email"] = email, ["roles"] = new JsonArray("editor") };

        // Disabling a user drops their queued invitations.
        (await host.Authoring.PostJson("users", Invite("disabled@example.com"))).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("users/disabled@example.com/disable")).Expect(HttpStatusCode.OK);
        await scheduler.RunPendingAsync(Ct);
        Assert.DoesNotContain(Mail(setup).Sent, m => m.To == "disabled@example.com");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.recovery_requests WHERE user_id = 'disabled@example.com'"));

        // Deleting a user drops theirs too.
        (await host.Authoring.PostJson("users", Invite("deleted@example.com"))).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("users/deleted@example.com/delete")).Expect(HttpStatusCode.OK);
        await scheduler.RunPendingAsync(Ct);
        Assert.DoesNotContain(Mail(setup).Sent, m => m.To == "deleted@example.com");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.recovery_requests WHERE email = 'deleted@example.com' OR user_id = 'deleted@example.com'"));

        // Revoking an invitation drops its queued email and leaves the user invited with no invitation pending.
        (await host.Authoring.PostJson("users", Invite("revoked@example.com"))).Expect(HttpStatusCode.Created);
        var revoked = (await host.Authoring.PostJson("users/revoked@example.com/invitation/revoke")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(revoked["invitationExpiresAt"]);
        await scheduler.RunPendingAsync(Ct);
        Assert.DoesNotContain(Mail(setup).Sent, m => m.To == "revoked@example.com");

        // A new invitation replaces the queued one: one email goes out for the address.
        var before = Mail(setup).Sent.Count(m => m.To == "again@example.com");
        (await host.Authoring.PostJson("users", Invite("again@example.com"))).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("users", Invite("again@example.com"))).Expect(HttpStatusCode.Created);
        await scheduler.RunPendingAsync(Ct);
        Assert.Equal(before + 1, Mail(setup).Sent.Count(m => m.To == "again@example.com"));
    }

    [Fact]
    public async Task The_mail_job_locks_the_user_before_claiming_a_queued_email_so_an_operation_holding_the_user_cannot_deadlock()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has one writer, so the job and the operation serialize before taking any rows.");
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity());
        (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com", ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Created);
        var storage = host.Services.GetRequiredService<IStorage>();
        // An operation's transaction locks the user's row, as disabling or inviting them does.
        var operation = await storage.BeginAsync(Ct);
        await operation.Identity.LockUserAsync("ola@example.com", Ct);
        var scheduler = host.Services.GetRequiredService<Jobs.JobScheduler>();
        var job = Task.Run(() => scheduler.RunPendingAsync(Ct), Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host,
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock' AND query LIKE '%FROM users WHERE id = $1 FOR UPDATE%'") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the mail job waits for the user's row");
            await Task.Delay(20, Ct);
        }
        // With the user's row held, the operation deletes the user's queued email: it must not wait on a row lock the job took first.
        await operation.Identity.DeletePendingEmailsAsync("ola@example.com", UserAccounts.InvitationEmailKinds, Ct);
        await operation.CommitAsync(Ct);
        await job.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.recovery_requests"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'users.recovery' AND state = 'failed'"));
    }

    [Fact]
    public async Task Users_and_roles_operations_need_their_permissions_and_deleting_redacts_the_events()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Access:Roles:people:0"] = "users.manage",
            ["Aronia:Access:Roles:people:1"] = "content.read",
            ["Aronia:Access:Roles:grantor:0"] = "roles.manage",
            ["Aronia:Access:Roles:grantor:1"] = "users.manage",
            ["Aronia:Access:Roles:grantor:2"] = "content.read",
            ["Aronia:Access:Roles:grantor:3"] = "content.write",
            ["Aronia:Access:Roles:grantor:4"] = "assets.upload",
            ["Aronia:Access:Roles:grantor:5"] = "assistant.use",
            ["Aronia:Access:Grants:hr@example.com:Roles:0"] = "people",
            ["Aronia:Access:Grants:lead@example.com:Roles:0"] = "grantor",
            ["Aronia:Access:Grants:new@example.com:Roles:0"] = "people",
            ["Aronia:Access:Grants:boss@example.com:Roles:0"] = "admin",
        });
        var host = setup.Host;
        var access = host.Services.GetRequiredService<Operations.Access.AccessOptions>();
        async Task<HttpClient> AsAsync(string user)
        {
            // Host code issues each one's first token as them (docs/spec/09-security.md#identity).
            var token = await host.Executor.ExecuteAsync(new Operations.Tokens.CreateToken { Name = user + "'s laptop", Scopes = ["admin"] },
                new Operations.ExecutionOptions(Operations.Actor.ForUser(user, access, ["*"])), Ct);
            return host.CreateAuthoringClient(token.Secret);
        }
        var roles = (await host.Authoring.GetJson("roles")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.Contains(roles, r => (string?)r!["name"] == "editor" && (string?)r["source"] == "builtIn");
        Assert.Contains(roles, r => (string?)r!["name"] == "people" && (string?)r["source"] == "configuration");

        // users.manage invites, but granting roles needs roles.manage too.
        using var hr = await AsAsync("hr@example.com");
        (await hr.PostJson("users", new JsonObject { ["email"] = "new@example.com" })).Expect(HttpStatusCode.Created);
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        var refused = (await hr.PostJson("users", new JsonObject { ["email"] = "other@example.com", ["roles"] = new JsonArray("viewer") })).Expect(HttpStatusCode.Forbidden).Json;
        Assert.Equal("missingPermission", (string?)refused["reason"]);
        // An empty list clears assigned roles, so it needs roles.manage too.
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PostJson("users", new JsonObject { ["email"] = "new@example.com", ["roles"] = new JsonArray() })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await hr.PutJson("users/new@example.com/roles", new JsonObject { ["roles"] = new JsonArray("viewer") })).Status);

        // roles.manage grants roles within its holder's own permissions only: editor (publish, delete) is beyond lead's.
        using var lead = await AsAsync("lead@example.com");
        (await lead.PutJson("users/new@example.com/roles", new JsonObject { ["roles"] = new JsonArray("author") })).Expect(HttpStatusCode.OK);
        var beyond = (await lead.PutJson("users/new@example.com/roles", new JsonObject { ["roles"] = new JsonArray("editor") })).Expect(HttpStatusCode.Forbidden).Json;
        Assert.Contains("content.publish", (string?)beyond["detail"], StringComparison.Ordinal);
        Assert.Equal("badInput", (string?)(await lead.PutJson("users/new@example.com/roles", new JsonObject { ["roles"] = new JsonArray("nope") })).Json["reason"]);

        // A user can't disable or delete themselves; an unknown user is not found; inviting a user who signed in is a conflict.
        Assert.Equal("ownUser", (string?)(await hr.PostJson("users/hr@example.com/disable")).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        Assert.Equal("user", (string?)(await hr.GetJson("users/ghost@example.com")).Expect(HttpStatusCode.NotFound).Json["reason"]);
        using var browser = new SignInBrowser();
        await browser.RegisterPasskeyAsync(LinkIn(LastTo(setup, "new@example.com"), "invitation"), cancellationToken: Ct);
        Assert.Equal("userExists", (string?)(await hr.PostJson("users", new JsonObject { ["email"] = "new@example.com" })).Expect(HttpStatusCode.Conflict).Json["reason"]);
        (await hr.PostJson("users", new JsonObject { ["email"] = "second@example.com" })).Expect(HttpStatusCode.Created);
        var listed = (await hr.GetJson("users?limit=1")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("new@example.com", (string?)listed["items"]![0]!["id"]);
        Assert.Equal("new@example.com", (string?)listed["next"]);
        var rest = (await hr.GetJson("users?limit=1&after=new@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("second@example.com", (string?)rest["items"]![0]!["id"]);
        Assert.Null(rest["next"]);

        // users.manage acts on a user's access only holding every permission they hold: hr can't disable, enable or delete
        // an administrator, or new@example.com (an author: content.write, beyond hr's).
        (await hr.PostJson("users", new JsonObject { ["email"] = "boss@example.com" })).Expect(HttpStatusCode.Created);
        foreach (var path in new[] { "users/boss@example.com/disable", "users/boss@example.com/enable", "users/boss@example.com/delete", "users/new@example.com/disable",
            "users/new@example.com/delete?dryRun=true" })
        {
            Assert.Equal("missingPermission", (string?)(await hr.PostJson(path)).Expect(HttpStatusCode.Forbidden).Json["reason"]);
        }
        Assert.Equal("active", (string?)(await hr.GetJson("users/new@example.com")).Json["state"]);
        Assert.Equal(HttpStatusCode.OK, (await host.Authoring.PostJson("users/boss@example.com/disable")).Status);
        Assert.Equal("missingPermission", (string?)(await lead.PostJson("users/boss@example.com/enable")).Expect(HttpStatusCode.Forbidden).Json["reason"]);

        // new@example.com connects an MCP host, has a token of their own, and invites someone (so identity rows name them).
        await PasskeySignInAsync(setup, browser);
        using (var asNew = await AsAsync("new@example.com"))
        {
            (await asNew.PostJson("users", new JsonObject { ["email"] = "third@example.com" })).Expect(HttpStatusCode.Created);
        }

        // Deleting (lead holds all of new's permissions): a dry run first (an agent would confirm with its token), then the
        // user is gone, and no event or identity row names them: their events, and the connection revoked with them, name a pseudonym.
        var dry = (await lead.PostJson("users/new@example.com/delete?dryRun=true")).Expect(HttpStatusCode.OK);
        Assert.NotEmpty(dry.Response.Headers.GetValues("Aronia-Confirm-Token").Single());
        Assert.Equal(HttpStatusCode.OK, (await hr.GetJson("users/new@example.com")).Status);
        (await lead.PostJson("users/new@example.com/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetJson("users/new@example.com")).Status);
        var all = new JsonArray([.. await EventsAsync(setup)]).ToJsonString();
        Assert.DoesNotContain("new@example.com", all, StringComparison.Ordinal);
        Assert.Contains("deleted-user:", all, StringComparison.Ordinal);
        var revoked = Assert.Single(await EventsAsync(setup, "authorization.revoked"));
        Assert.StartsWith("deleted-user:", (string?)revoked["payload"]!["user"], StringComparison.Ordinal);
        await using var connection = await TestDb.OpenAsync(host);
        foreach (var table in new[] { "users", "grants", "user_logins", "passkeys", "user_secrets", "user_links", "user_sessions", "authorizations", "api_tokens",
            "throttle_hits", "recovery_requests" })
        {
            Assert.True(await connection.RowsNamingAsync(table, "new@example.com") == 0, $"{table} still names the deleted user");
        }
        var third = (await hr.GetJson("users/third@example.com")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("invited", (string?)third["state"]);
    }

    [Fact]
    public async Task Grant_keys_name_email_users_whatever_their_case_and_two_spellings_of_one_are_refused()
    {
        await using (var setup = await StartAsync(role: "viewer", extra: new() { ["Aronia:Access:Grants:Ola@Example.COM:Roles:0"] = "editor" }))
        {
            await InviteAsync(setup, "ola@example.com", "Ola");
            var ola = (await setup.Host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json;
            Assert.Contains(ola["roles"]!.AsArray(), r => (string?)r!["role"] == "editor" && (string?)r["source"] == "configuration");
        }
        // Two grants of one user are refused at startup: kari@example.com is granted by StartAsync already, and a second
        // spelling of the address in code, or a grant naming them as its User, is another grant of them.
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(configure: cms =>
        {
            cms.Services.Configure<AspNetCore.AroniaHostOptions>(o => o.Access.Grants["Kari@Example.com"] = new() { Roles = ["admin"] });
            cms.AddMcp();
        }));
        Assert.Contains("'Kari@Example.com' and 'kari@example.com', which grant the same user", failure.ToString(), StringComparison.Ordinal);
        failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(extra: new() { ["Aronia:Access:Grants:kari:User"] = "KARI@example.com", ["Aronia:Access:Grants:kari:Roles:0"] = "admin" }));
        Assert.Contains("'kari' and 'kari@example.com', which grant the same user", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_grant_is_named_so_environment_variables_can_set_it_and_the_map_of_users_to_roles_is_refused()
    {
        // #6 of the v1 stress tests' open findings: a grant's key was the address, which Kubernetes refuses in an
        // environment variable name. A grant has a name now, and says its user when the name isn't it.
        await using (var setup = await StartAsync(role: "viewer", extra: new() { ["Aronia:Access:Grants:ops:User"] = "Ola@Example.com", ["Aronia:Access:Grants:ops:Roles:0"] = "editor" }))
        {
            await InviteAsync(setup, "ola@example.com", "Ola");
            var ola = (await setup.Host.Authoring.GetJson("users/ola@example.com")).Expect(HttpStatusCode.OK).Json;
            Assert.Contains(ola["roles"]!.AsArray(), r => (string?)r!["role"] == "editor" && (string?)r["source"] == "configuration");
        }
        // The form before v1 (Grants:{user}:0 = role) binds as a grant without roles: refused, with the new form named.
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:0"] = "editor" }));
        Assert.Contains("Aronia:Access:Grants:ola@example.com has no roles", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains("Aronia__Access__Grants__ops__User=ops@example.com", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Passwords_where_allowed_sign_in_with_a_lockout()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true" });
        var host = setup.Host;
        await InviteAsync(setup, "ola@example.com", "Ola", "editor");
        using var browser = new SignInBrowser();
        await browser.FollowAsync(LinkIn(LastTo(setup, "ola@example.com"), "invitation"), cancellationToken: Ct);
        Assert.Contains("Or set a password", browser.Html, StringComparison.Ordinal);
        async Task<HttpResponseMessage> SetAsync(string password)
        {
            using var http = new HttpClient(new SocketsHttpHandler { CookieContainer = browser.Cookies, UseCookies = true, AllowAutoRedirect = false });
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(host.Address!, "/auth/password"))
            {
                Content = new FormUrlEncodedContent([
                    KeyValuePair.Create("flow", Regex.Match(browser.Html!, "name=\"flow\" value=\"([^\"]+)\"").Groups[1].Value),
                    KeyValuePair.Create("csrf", WebUtility.HtmlDecode(Regex.Match(browser.Html!, "name=\"csrf\" value=\"([^\"]+)\"").Groups[1].Value)),
                    KeyValuePair.Create("password", password)]),
            };
            request.Headers.Add("Origin", host.Address!.GetLeftPart(UriPartial.Authority));
            return await http.SendAsync(request, Ct);
        }
        using (var weak = await SetAsync("short"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        }
        using (var set = await SetAsync("correct horse battery staple"))
        {
            Assert.Equal(HttpStatusCode.SeeOther, set.StatusCode);
        }
        Assert.True((bool)(await host.Authoring.GetJson("users/ola@example.com")).Json["signIn"]!["password"]!);

        var (url, _, _) = AuthorizeUrl(setup);
        await browser.FollowAsync(url, cancellationToken: Ct);
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(400, (await browser.PasswordSignInAsync("ola@example.com", "wrong password " + i, Ct)).Status);
        }
        // Locked: even the right password is refused, until the lockout ends, as a wrong one or an unknown address is.
        var locked = await browser.PasswordSignInAsync("ola@example.com", "correct horse battery staple", Ct);
        Assert.Equal(400, locked.Status);
        static string Said(string html) => Regex.Replace(html, "value=\"[^\"]*\"", "");
        var refusal = Said(browser.Html!);
        Assert.Contains("stops working for a while", refusal, StringComparison.Ordinal);
        Assert.Equal(400, (await browser.PasswordSignInAsync("ola@example.com", "a wrong password", Ct)).Status);
        Assert.Equal(refusal, Said(browser.Html!));
        Assert.Equal(400, (await browser.PasswordSignInAsync("nobody@example.com", "a wrong password", Ct)).Status);
        Assert.Equal(refusal.Replace("ola@example.com", "", StringComparison.Ordinal), Said(browser.Html!).Replace("nobody@example.com", "", StringComparison.Ordinal));
        host.Clock.Advance(TimeSpan.FromMinutes(16));
        (url, _, _) = AuthorizeUrl(setup);
        await browser.FollowAsync(url, cancellationToken: Ct);
        var (status, consent) = await browser.PasswordSignInAsync("ola@example.com", "correct horse battery staple", Ct);
        Assert.Equal(303, status);
        Assert.Equal("/oauth/consent", consent.AbsolutePath);
    }

    [Fact]
    public async Task Without_an_issuer_the_identity_endpoints_answer_only_a_loopback_host()
    {
        await using var setup = await StartAsync();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/oauth/authorize?client_id=x", "/auth/recover", "/oauth/signin?request=x" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(setup.Host.Address!, path));
            request.Headers.Host = "rebound.example.net";
            using var response = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.MisdirectedRequest, response.StatusCode);
        }
        using var loopback = await http.GetAsync(new Uri(setup.Host.Address!, "/.well-known/oauth-authorization-server"), Ct);
        Assert.Equal(HttpStatusCode.OK, loopback.StatusCode);
    }

    [Fact]
    public async Task An_oidc_only_installation_invites_without_a_link_and_invitations_are_throttled_per_address()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:BuiltInUsers"] = "false" });
        var invited = await InviteAsync(setup, "kari@example.com", "Kari", "viewer");
        Assert.Null(invited["expiresAt"]);
        var mail = LastTo(setup, "kari@example.com");
        Assert.DoesNotContain("/auth/", mail.Text, StringComparison.Ordinal);
        Assert.Contains("Sign in with", mail.Text, StringComparison.Ordinal);

        // One way to sign in: straight to the provider, no sign-in page; the invited user is who signs in.
        using (var browser = new Browser())
        {
            var (tokens, _, _) = await SignInAsync(setup, browser);
            Assert.Equal(1, setup.Oidc.SignIns);
            Assert.Equal(HttpStatusCode.OK, await McpStatusAsync(setup, (string)tokens["access_token"]!));
        }
        Assert.Equal("active", (string?)(await setup.Host.Authoring.GetJson("users/kari@example.com")).Json["state"]);
        Assert.Equal(HttpStatusCode.NotFound, (await new HttpClient().GetAsync(new Uri(setup.Host.Address!, "/auth/recover"), Ct)).StatusCode);

        // Five invitations to one address an hour; the sixth is refused.
        for (var i = 0; i < 4; i++)
        {
            (await setup.Host.Authoring.PostJson("users", new JsonObject { ["email"] = "busy@example.com" })).Expect(HttpStatusCode.Created);
        }
        (await setup.Host.Authoring.PostJson("users", new JsonObject { ["email"] = "busy@example.com" })).Expect(HttpStatusCode.Created);
        var throttled = (await setup.Host.Authoring.PostJson("users", new JsonObject { ["email"] = "busy@example.com" })).Expect((HttpStatusCode)429).Json;
        Assert.Equal("tooManyEmails", (string?)throttled["reason"]);
    }

    [Fact]
    public async Task Without_sign_in_pages_inviting_is_unavailable()
    {
        await using var host = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>());
        var refused = (await host.Authoring.PostJson("users", new JsonObject { ["email"] = "ola@example.com" })).Expect(HttpStatusCode.ServiceUnavailable).Json;
        Assert.Equal("emailUnavailable", (string?)refused["reason"]);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Authoring.GetJson("users/ola@example.com")).Status);
    }
}
