using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The host's pages and emails in the person's language (M11-D, docs/spec/13-admin.md#choosing-the-language): a page
/// is in the person's preference when it knows who they are (an invitation or recovery link's user, the signed-in
/// person), else the browser's <c>Accept-Language</c> among the shipped languages (<c>no</c> and <c>nn</c> choose
/// <c>nb</c>), else English, with <c>&lt;html lang&gt;</c> set; an invitation email is in the language it was sent in,
/// a recovery email and the notice after it in the person's preference.
/// </summary>
public sealed partial class RemoteMcpTests
{
    private static string LangOf(string? html) => Regex.Match(html ?? "", "<html lang=\"([^\"]+)\">").Groups[1].Value;

    private static async Task<(string Lang, string Html)> PageAsync(AroniaTestHost host, string path, string? acceptLanguage, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var browser = new SignInBrowser { AcceptLanguage = acceptLanguage };
        using var response = await browser.GetAsync(new Uri(host.Address!, path), Ct);
        var html = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"{path}: {(int)response.StatusCode} {html}");
        return (LangOf(html), html);
    }

    [Fact]
    public async Task The_host_s_pages_take_the_admin_s_look_from_a_stylesheet_the_host_serves()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;
        using var browser = new SignInBrowser();
        using var page = await browser.GetAsync(new Uri(host.Address!, "/auth/recover"), Ct);
        var html = await page.Content.ReadAsStringAsync(Ct);
        // No inline style anywhere: the CSP allows only the host's own stylesheet (M12-B).
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("style-src 'self'; font-src 'self';", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("sha256-", csp.Split("script-src")[0], StringComparison.Ordinal);
        Assert.DoesNotMatch("<style[\\s>]|\\sstyle=", html);
        Assert.Contains("class=\"brand\"><img class=\"mark\" src=\"/auth/assets/aronia-berry.webp\"", html, StringComparison.Ordinal);
        Assert.Contains("img-src 'self' https:;", csp, StringComparison.Ordinal);
        var href = Regex.Match(html, "<link rel=\"stylesheet\" href=\"([^\"]+)\">").Groups[1].Value;
        Assert.StartsWith("/auth/assets/pages.css?v=", href, StringComparison.Ordinal);

        // The stylesheet: CSS with the admin's tokens, light and dark, cached for good under its version.
        using var css = await browser.GetAsync(new Uri(host.Address!, href.Replace("&amp;", "&", StringComparison.Ordinal)), Ct);
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        Assert.Contains("immutable", css.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
        Assert.Equal("nosniff", css.Headers.GetValues("X-Content-Type-Options").Single());
        var text = await css.Content.ReadAsStringAsync(Ct);
        Assert.Contains("--accent-solid: #4a40b4;", text, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme: dark", text, StringComparison.Ordinal);

        // Figtree, beside the stylesheet (M16-A): both files it names, as fonts; nothing else under that name.
        foreach (var font in new[] { "figtree-latin.woff2", "figtree-latin-ext.woff2" })
        {
            Assert.Contains($"url(\"{font}\")", text, StringComparison.Ordinal);
            using var file = await browser.GetAsync(new Uri(host.Address!, $"/auth/assets/{font}"), Ct);
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal("font/woff2", file.Content.Headers.ContentType?.MediaType);
            Assert.Equal("wOF2", Encoding.ASCII.GetString((await file.Content.ReadAsByteArrayAsync(Ct))[..4]));
        }
        // The product mark (the Aronia berry), beside them.
        using var mark = await browser.GetAsync(new Uri(host.Address!, "/auth/assets/aronia-berry.webp"), Ct);
        Assert.Equal(HttpStatusCode.OK, mark.StatusCode);
        Assert.Equal("image/webp", mark.Content.Headers.ContentType?.MediaType);
        using var missing = await browser.GetAsync(new Uri(host.Address!, "/auth/assets/other.woff2"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        // An old version's URL isn't cached for good.
        using var stale = await browser.GetAsync(new Uri(host.Address!, "/auth/assets/pages.css?v=old"), Ct);
        Assert.Equal("no-cache", stale.Headers.CacheControl?.ToString());

        // Error pages carry it too.
        var error = await PageAsync(host, "/oauth/signin?request=nothing", null, HttpStatusCode.BadRequest);
        Assert.Contains("/auth/assets/pages.css?v=", error.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_without_a_known_person_follows_the_browser_s_language_then_english()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true" });
        var host = setup.Host;

        // The sign-in page of an authorization request: nobody is known yet.
        var (url, _, _) = AuthorizeUrl(setup);
        using (var english = new SignInBrowser())
        {
            await english.FollowAsync(url, new Uri(setup.RedirectUri), Ct);
            Assert.Equal("en", LangOf(english.Html));
            Assert.Contains("Sign in with a passkey", english.Html, StringComparison.Ordinal);
            Assert.Contains("data-waiting=\"Waiting for your passkey…\"", english.Html, StringComparison.Ordinal);
        }
        using (var norwegian = new SignInBrowser { AcceptLanguage = "nb-NO,nb;q=0.9,en-US;q=0.8,en;q=0.7" })
        {
            await norwegian.FollowAsync(url, new Uri(setup.RedirectUri), Ct);
            Assert.Equal("nb", LangOf(norwegian.Html));
            Assert.Contains("Logg inn for å koble til Claude", norwegian.Html, StringComparison.Ordinal);
            Assert.Contains("Logg inn med en passnøkkel", norwegian.Html, StringComparison.Ordinal);
            Assert.Contains("Eller med passordet ditt:", norwegian.Html, StringComparison.Ordinal);
            // The passkey script's messages come from the page, in its language (the script is fixed, for its CSP hash).
            Assert.Contains("data-waiting=\"Venter på passnøkkelen din …\"", norwegian.Html, StringComparison.Ordinal);
            Assert.Contains("data-cancelled=\"Avbrutt, eller ingen passnøkkel ble valgt.\"", norwegian.Html, StringComparison.Ordinal);
            // A wrong password is told in the page's language.
            var (status, _) = await norwegian.PasswordSignInAsync("nobody@example.com", "wrong password here", Ct);
            Assert.Equal(400, status);
            Assert.Contains("E-postadressen eller passordet er feil.", norwegian.Html, StringComparison.Ordinal);
        }

        // Accept-Language's order and quality count; no and nn choose nb; a language the host doesn't ship is skipped.
        Assert.Equal("nb", (await PageAsync(host, "/auth/recover", "no")).Lang);
        Assert.Equal("nb", (await PageAsync(host, "/auth/recover", "nn-NO,en;q=0.5")).Lang);
        Assert.Equal("da", (await PageAsync(host, "/auth/recover", "da-DK,en;q=0.8")).Lang);
        Assert.Equal("sv", (await PageAsync(host, "/auth/recover", "sv-SE,en;q=0.8")).Lang);
        Assert.Equal("de", (await PageAsync(host, "/auth/recover", "de-DE,en;q=0.8")).Lang);
        Assert.Equal("fr", (await PageAsync(host, "/auth/recover", "fr-FR,en;q=0.8")).Lang);
        Assert.Equal("nb", (await PageAsync(host, "/auth/recover", "es-ES,es;q=0.9,nb;q=0.8")).Lang);
        Assert.Equal("en", (await PageAsync(host, "/auth/recover", "es-ES,en;q=0.9,nb;q=0.8")).Lang);
        Assert.Equal("en", (await PageAsync(host, "/auth/recover", "ja-JP")).Lang);
        Assert.Equal("en", (await PageAsync(host, "/auth/recover", null)).Lang);
        var recover = await PageAsync(host, "/auth/recover", "nb");
        Assert.Contains("<title>Sett opp en ny passnøkkel</title>", recover.Html, StringComparison.Ordinal);
        Assert.Contains("Send meg en lenke", recover.Html, StringComparison.Ordinal);

        // Error pages too.
        var error = await PageAsync(host, "/oauth/signin?request=nothing", "nb", HttpStatusCode.BadRequest);
        Assert.Equal("nb", error.Lang);
        Assert.Contains("Ingenting å logge inn på", error.Html, StringComparison.Ordinal);
        Assert.Contains("Nothing to sign in to", (await PageAsync(host, "/oauth/signin?request=nothing", null, HttpStatusCode.BadRequest)).Html, StringComparison.Ordinal);
        var device = await PageAsync(host, "/oauth/device", "nb");
        Assert.Contains("Logg inn i Aronia-CLI-en", device.Html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_person_s_preference_beats_the_browser_on_their_pages_and_emails_follow_it()
    {
        await using var setup = await StartAsync();
        var host = setup.Host;

        // Invited in Norwegian: the email is in Norwegian, and so is the invitation's page in an English browser.
        (await host.Authoring.PostJson("users", new JsonObject
        {
            ["email"] = "ola@example.com", ["name"] = "Ola Nordmann", ["roles"] = new JsonArray("editor"), ["language"] = "nb",
        })).Expect(HttpStatusCode.Created);
        await host.Services.GetRequiredService<Jobs.JobScheduler>().RunPendingAsync(Ct);
        var invitation = LastTo(setup, "ola@example.com");
        Assert.Equal("nb", invitation.Language);
        Assert.StartsWith("Du er invitert til ", invitation.Subject, StringComparison.Ordinal);
        Assert.StartsWith("Hei Ola Nordmann,", invitation.Text, StringComparison.Ordinal);
        Assert.Contains("har invitert deg til å redigere innhold", invitation.Text, StringComparison.Ordinal);
        Assert.Matches(@"Lenken virker én gang, til \d\d\.\d\d\.\d{4} kl\. \d\d:\d\d UTC\.", invitation.Text);

        using var browser = new SignInBrowser { AcceptLanguage = "en-US,en;q=0.9" };
        await browser.FollowAsync(LinkIn(invitation, "invitation"), cancellationToken: Ct);
        Assert.Equal("nb", LangOf(browser.Html));
        Assert.Contains("Velkommen til", browser.Html, StringComparison.Ordinal);
        Assert.Contains("Registrer en passnøkkel", browser.Html, StringComparison.Ordinal);
        await browser.RegisterPasskeyAsync(LinkIn(invitation, "invitation"), cancellationToken: Ct);
        Assert.Equal("nb", LangOf(browser.Html));
        Assert.Contains("Alt er klart", browser.Html, StringComparison.Ordinal);

        // The step-up page knows who is signed in: their language.
        await browser.FollowAsync(new Uri(host.Address!, "/auth/step-up?return=/admin"), cancellationToken: Ct);
        Assert.Equal("nb", LangOf(browser.Html));
        Assert.Contains("Bekreft at det er deg", browser.Html, StringComparison.Ordinal);
        Assert.Contains("Bekreft med passnøkkelen din", browser.Html, StringComparison.Ordinal);

        // The recovery email, and the notice after the recovery, are in the person's language.
        await RequestRecoveryAsync(setup, "ola@example.com");
        var recovery = LastTo(setup, "ola@example.com");
        Assert.Equal("nb", recovery.Language);
        Assert.StartsWith("Sett opp en ny passnøkkel for ", recovery.Subject, StringComparison.Ordinal);
        Assert.Contains("Noen (forhåpentligvis du) har bedt om å gjenopprette innloggingen", recovery.Text, StringComparison.Ordinal);
        using (var recovering = new SignInBrowser { AcceptLanguage = "en" })
        {
            await recovering.RegisterPasskeyAsync(LinkIn(recovery, "recovery"), cancellationToken: Ct);
            Assert.Equal("nb", LangOf(recovering.Html));
        }
        var notice = LastTo(setup, "ola@example.com");
        Assert.StartsWith("Innloggingen din på ", notice.Subject, StringComparison.Ordinal);
        Assert.Contains("En ny passnøkkel ble satt opp for ola@example.com", notice.Text, StringComparison.Ordinal);

        // Someone invited without a language gets English, and their pages follow their browser until they choose.
        await InviteAsync(setup, "kari.nordmann@example.com", "Kari", "editor");
        var english = LastTo(setup, "kari.nordmann@example.com");
        Assert.Equal("en", english.Language);
        Assert.StartsWith("You're invited to ", english.Subject, StringComparison.Ordinal);
        Assert.StartsWith("Hello Kari,", english.Text, StringComparison.Ordinal);
        using var kari = new SignInBrowser { AcceptLanguage = "nb" };
        await kari.FollowAsync(LinkIn(english, "invitation"), cancellationToken: Ct);
        Assert.Equal("nb", LangOf(kari.Html));
        kari.AcceptLanguage = null;
        await kari.FollowAsync(LinkIn(english, "invitation"), cancellationToken: Ct);
        Assert.Equal("en", LangOf(kari.Html));
        Assert.Contains("Welcome to", kari.Html, StringComparison.Ordinal);
    }
}
