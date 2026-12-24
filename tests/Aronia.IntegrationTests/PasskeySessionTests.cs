using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Removing a passkey ends what was signed in with it (docs/spec/09-security.md#identity).</summary>
public sealed partial class RemoteMcpTests
{
    /// <summary>Another browser of the same person, signed in on the host's pages with a passkey.</summary>
    private static async Task<SignInBrowser> SignedInWithAsync(Setup setup, SoftwarePasskey passkey)
    {
        var browser = new SignInBrowser(passkey);
        await browser.FollowAsync(new Uri(setup.Host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
        await browser.SignInAsync(null, new Uri(setup.Host.Address!, "/admin/"), Ct);
        return browser;
    }

    private static async Task<string> AddPasskeyAsync(Setup setup, HttpClient person, SoftwarePasskey passkey, string name)
    {
        if (!person.DefaultRequestHeaders.Contains("Origin"))
        {
            person.DefaultRequestHeaders.Add("Origin", setup.Host.Address!.GetLeftPart(UriPartial.Authority));
        }
        var options = (await person.PostJson("passkeys/options")).Expect(HttpStatusCode.OK).Json["options"]!;
        var credential = passkey.Create(options.ToJsonString(), setup.Host.Address!.GetLeftPart(UriPartial.Authority));
        return (string)(await person.PostJson("passkeys", new JsonObject { ["credential"] = credential, ["name"] = name })).Expect(HttpStatusCode.Created).Json["id"]!;
    }

    private static async Task<bool> SignedOutAsync(Setup setup, SignInBrowser browser) =>
        (await Record.ExceptionAsync(() => browser.SessionTokenAsync(setup.Host.Address!, Ct))) is SignInBrowserException { Status: 401 };

    [Fact]
    public async Task Removing_a_passkey_ends_the_sessions_started_or_stepped_up_with_it_and_only_those()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "admin" });
        using var laptop = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, laptop);
        using var phoneKey = new SoftwarePasskey();
        var phoneId = await AddPasskeyAsync(setup, ola, phoneKey, "Phone");

        using var phone = await SignedInWithAsync(setup, phoneKey);
        using var phoneClient = await SessionClientAsync(setup, phone);
        // A token made in that session goes with it, as when signing out.
        var made = (string)(await phoneClient.PostJson("tokens", new JsonObject { ["name"] = "From the phone", ["scopes"] = new JsonArray("content:read") })).Expect(HttpStatusCode.Created).Json["secret"]!;
        using var madeClient = setup.Host.CreateAuthoringClient(made);
        (await madeClient.GetJson("sites")).Expect(HttpStatusCode.OK);
        // Started with the first passkey, then stepped up with the phone's.
        using var tablet = await SignedInWithAsync(setup, laptop.Passkey);
        await StepUpWithAsync(setup, tablet, phoneKey);
        // Started with the first passkey and never near the phone.
        using var desk = await SignedInWithAsync(setup, laptop.Passkey);

        var list = (await ola.GetJson("passkeys")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray();
        Assert.True((bool)list.Single(p => (string?)p!["name"] != "Phone")!["current"]!);
        Assert.Null(list.Single(p => (string?)p!["name"] == "Phone")!["current"]);

        var left = (await ola.PostJson($"passkeys/{phoneId}/delete")).Expect(HttpStatusCode.OK).Json;
        Assert.Null(left["signedOut"]);
        Assert.True(await SignedOutAsync(setup, phone));
        (await phoneClient.GetJson("passkeys")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
        (await madeClient.GetJson("sites")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
        Assert.True(await SignedOutAsync(setup, tablet));
        Assert.False(await SignedOutAsync(setup, desk));
        Assert.False(await SignedOutAsync(setup, laptop));
        (await ola.GetJson("passkeys")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Removing_the_passkey_a_session_was_started_with_signs_it_out_too()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var laptop = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, laptop);
        using var phoneKey = new SoftwarePasskey();
        await AddPasskeyAsync(setup, ola, phoneKey, "Phone");
        var own = (string)(await ola.GetJson("passkeys")).Json["items"]!.AsArray().Single(p => p!["current"] is not null)!["id"]!;

        // A dry run says so and ends nothing.
        Assert.True((bool)(await ola.PostJson($"passkeys/{own}/delete?dryRun=true")).Expect(HttpStatusCode.OK).Json["signedOut"]!);
        Assert.False(await SignedOutAsync(setup, laptop));

        Assert.True((bool)(await ola.PostJson($"passkeys/{own}/delete")).Expect(HttpStatusCode.OK).Json["signedOut"]!);
        (await ola.GetJson("passkeys")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenExpired");
        Assert.True(await SignedOutAsync(setup, laptop));
        using var phone = await SignedInWithAsync(setup, phoneKey);
        Assert.False(await SignedOutAsync(setup, phone));
    }

    [Fact]
    public async Task A_session_that_stays_loses_the_step_up_made_with_the_removed_passkey()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var laptop = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, laptop);
        using var phoneKey = new SoftwarePasskey();
        var phoneId = await AddPasskeyAsync(setup, ola, phoneKey, "Phone");
        await StepUpWithAsync(setup, laptop, phoneKey);
        Assert.Null((await ola.PostJson($"passkeys/{phoneId}/delete")).Expect(HttpStatusCode.OK).Json["signedOut"]);
        (await ola.PostJson("passkeys/options")).Problem(HttpStatusCode.Forbidden, "refused", "stepUpRequired");
        await laptop.StepUpAsync(new Uri(setup.Host.Address!, "/auth/step-up?return=%2Fadmin%2F"), cancellationToken: Ct);
        (await ola.PostJson("passkeys/options")).Expect(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_recovery_that_replaces_the_passkeys_ends_every_session()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        using var laptop = await ReviewerAsync(setup);
        using var ola = await SessionClientAsync(setup, laptop);
        // An administrator's link always replaces what the person had.
        var link = (string)(await setup.Host.Authoring.PostConfirmed("users/ola@example.com/recover", new JsonObject { ["delivery"] = "link" })).Expect(HttpStatusCode.OK).Json["link"]!;
        using var again = new SignInBrowser();
        await again.RegisterPasskeyAsync(new Uri(link), cancellationToken: Ct);
        Assert.True(await SignedOutAsync(setup, laptop));
        (await ola.GetJson("passkeys")).Problem(HttpStatusCode.Unauthorized, "unauthenticated", "tokenRevoked");
        Assert.False(await SignedOutAsync(setup, again));
    }

    /// <summary>Steps a browser's session up with another passkey than the one it carries.</summary>
    private static async Task StepUpWithAsync(Setup setup, SignInBrowser browser, SoftwarePasskey passkey)
    {
        // The same browser (its cookies), answering with the other passkey, which outlives this.
        var other = new SignInBrowser(passkey);
        other.Cookies.Add(browser.Cookies.GetAllCookies());
        await other.StepUpAsync(new Uri(setup.Host.Address!, "/auth/step-up?return=%2Fadmin%2F"), cancellationToken: Ct);
    }
}
