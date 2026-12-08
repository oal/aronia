using System.Net;
using Aronia.Admin;
using Aronia.Mcp;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The local developer's sign-in from a real browser: the sign-in page sends Referrer-Policy: no-referrer, so the
/// browser's form post carries Origin: null with Sec-Fetch-Site: same-origin, and that must not read as a foreign page.
/// </summary>
public sealed class LocalSignInFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_local_developer_signs_in_to_the_admin_from_a_browser_post_with_origin_null()
    {
        await using var host = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(
            cms => cms.AddSite<Example.Model.MainSite>().AddMcp().AddAdmin(), DateTimeOffset.UtcNow, listen: true);
        using var browser = new SignInBrowser();
        await browser.FollowAsync(new Uri(host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
        Assert.Contains("data-local", browser.Html, StringComparison.Ordinal);

        var landed = await browser.SignInAsync("local", new Uri(host.Address!, "/admin/"), Ct);

        Assert.Equal("/admin/", landed.AbsolutePath);
        var token = await browser.SessionTokenAsync(host.Address!, Ct);
        Assert.False(string.IsNullOrEmpty((string?)token["access_token"]));
    }

    [Fact]
    public async Task An_origin_null_post_from_another_site_is_still_refused()
    {
        await using var host = await AroniaTestHost.StartAsync<Example.Model.ExampleModel>(
            cms => cms.AddSite<Example.Model.MainSite>().AddMcp().AddAdmin(), DateTimeOffset.UtcNow, listen: true);
        using var http = host.CreateAuthoringClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "changesets");
        request.Headers.Add("Origin", "null");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var refused = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        // The same request from the CLI (no Origin) is the local developer.
        using var allowed = await http.GetAsync("changesets", Ct);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }
}
