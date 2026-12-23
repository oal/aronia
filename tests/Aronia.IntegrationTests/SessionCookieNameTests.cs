using System.Net;
using Aronia.Admin;
using Aronia.AspNetCore;
using Aronia.Mcp;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>
/// The identity cookies' names (docs/spec/09-security.md#identity): browsers keep cookies per host name, not per port, so in
/// development a host on a port other than 80 or 443 puts its port in them and two hosts on one machine don't sign each
/// other out; elsewhere they keep their plain names; <c>Aronia:Identity:SessionCookie</c> names the session cookie anywhere.
/// </summary>
public sealed class SessionCookieNameTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(IReadOnlyDictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<Example.Model.ExampleModel>(cms => cms.AddSite<Example.Model.MainSite>().AddMcp().AddAdmin(), DateTimeOffset.UtcNow,
            configuration, listen: true);

    private static async Task SignInLocallyAsync(SignInBrowser browser, AroniaTestHost host)
    {
        await browser.FollowAsync(new Uri(host.Address!, "/auth/signin?return=%2Fadmin%2F"), cancellationToken: Ct);
        Assert.Equal("/admin/", (await browser.SignInAsync("local", new Uri(host.Address!, "/admin/"), Ct)).AbsolutePath);
    }

    private static string[] Names(SignInBrowser browser, Uri address) => [.. browser.Cookies.GetCookies(address).Select(c => c.Name).Order(StringComparer.Ordinal)];

    private static async Task<string[]> SetCookiesAsync(Uri url)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false });
        using var response = await http.GetAsync(url, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response.Headers.TryGetValues("Set-Cookie", out var values) ? [.. values.Select(v => v[..v.IndexOf('=', StringComparison.Ordinal)])] : [];
    }

    [Fact]
    public async Task Two_development_hosts_on_one_machine_keep_their_own_sessions()
    {
        await using var first = await StartAsync();
        await using var second = await StartAsync();
        Assert.NotEqual(first.Address!.Port, second.Address!.Port);
        using var browser = new SignInBrowser();

        await SignInLocallyAsync(browser, first);
        await SignInLocallyAsync(browser, second);

        // The browser sends both to either port (cookies are per host name); each host reads its own.
        Assert.Equal(new[] { $"aronia_session_{first.Address.Port}", $"aronia_session_{second.Address.Port}" }.Order(StringComparer.Ordinal),
            Names(browser, first.Address).Where(n => n.StartsWith("aronia_session", StringComparison.Ordinal)));
        Assert.DoesNotContain("aronia_session", Names(browser, first.Address));
        var firstToken = await browser.SessionTokenAsync(first.Address, Ct);
        var secondToken = await browser.SessionTokenAsync(second.Address, Ct);
        Assert.False(string.IsNullOrEmpty((string?)firstToken["access_token"]));
        Assert.False(string.IsNullOrEmpty((string?)secondToken["access_token"]));

        // Signing out of one leaves the other signed in.
        Assert.Equal(204, await browser.SignOutAsync(second.Address, (string?)secondToken["csrf"], Ct));
        var failure = await Assert.ThrowsAsync<SignInBrowserException>(() => browser.SessionTokenAsync(second.Address, Ct));
        Assert.Equal(401, failure.Status);
        Assert.False(string.IsNullOrEmpty((string?)(await browser.SessionTokenAsync(first.Address, Ct))["access_token"]));

        // The recovery and device pages' form cookies take the port too.
        Assert.Contains($"aronia_recover_{first.Address.Port}", await SetCookiesAsync(new Uri(first.Address, "/auth/recover")));
        Assert.Contains($"aronia_device_{first.Address.Port}", await SetCookiesAsync(new Uri(first.Address, "/oauth/device")));
    }

    [Fact]
    public async Task A_configured_session_cookie_name_is_used_as_it_is()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Identity:SessionCookie"] = "cms_session" });
        using var browser = new SignInBrowser();

        await SignInLocallyAsync(browser, host);

        var names = Names(browser, host.Address!);
        Assert.Contains("cms_session", names);
        Assert.DoesNotContain(names, n => n.StartsWith("aronia_session", StringComparison.Ordinal));
        var token = await browser.SessionTokenAsync(host.Address!, Ct);
        Assert.False(string.IsNullOrEmpty((string?)token["access_token"]));
        Assert.Equal(204, await browser.SignOutAsync(host.Address!, (string?)token["csrf"], Ct));
        Assert.DoesNotContain("cms_session", Names(browser, host.Address!));
    }

    [Fact]
    public async Task Outside_development_the_names_stay_plain_whatever_the_port()
    {
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com/",
            ["Aronia:Email:Smtp:Host"] = "mail.example.com",
        });

        Assert.Contains("aronia_recover", await SetCookiesAsync(new Uri(host.Address!, "/auth/recover")));
        Assert.Contains("aronia_device", await SetCookiesAsync(new Uri(host.Address!, "/oauth/device")));
    }

    [Fact]
    public async Task Outside_development_a_person_signs_in_with_the_plain_session_cookie()
    {
        // The issuer must be the address the browser uses, so the host also listens on a port chosen up front.
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var address = new Uri($"http://localhost:{port}/");
        await using var host = await StartAsync(new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = "staging",
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = address.ToString(),
            ["Aronia:Email:Sender"] = "none",
            ["Aronia:Access:Grants:owner@example.com:Roles:0"] = "admin",
            ["Kestrel:Endpoints:Issuer:Url"] = $"http://127.0.0.1:{port}",
        });
        var (link, _) = await host.Services.IssueRecoveryLinkAsync("owner@example.com", Ct);
        Assert.StartsWith(address.ToString(), link, StringComparison.Ordinal);
        using var browser = new SignInBrowser();

        await browser.RegisterPasskeyAsync(new Uri(link), cancellationToken: Ct);

        var names = Names(browser, address);
        Assert.Contains("aronia_session", names);
        Assert.DoesNotContain($"aronia_session_{port}", names);
        var token = await browser.SessionTokenAsync(address, Ct);
        Assert.False(string.IsNullOrEmpty((string?)token["access_token"]));
        Assert.Equal("owner@example.com", (string?)token["user"]!["id"]);
    }

    [Theory]
    [InlineData("__Host-session", "__Host- or __Secure- prefix")]
    [InlineData("__Secure-session", "__Host- or __Secure- prefix")]
    [InlineData("aronia session", "letters, digits")]
    [InlineData("aronia_recover", "Aronia's other cookies")]
    [InlineData("aronia_preview_s_1", "Aronia's other cookies")]
    [InlineData("aronia_flow_x", "Aronia's other cookies")]
    public async Task A_session_cookie_name_that_cannot_work_stops_the_host(string name, string reason)
    {
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(new Dictionary<string, string?> { ["Aronia:Identity:SessionCookie"] = name }));
        Assert.Contains($"Aronia:Identity:SessionCookie ('{name}')", failure.ToString(), StringComparison.Ordinal);
        Assert.Contains(reason, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_blank_session_cookie_name_is_unset()
    {
        await using var host = await StartAsync(new Dictionary<string, string?> { ["Aronia:Identity:SessionCookie"] = " " });
        using var browser = new SignInBrowser();

        await SignInLocallyAsync(browser, host);

        Assert.Contains($"aronia_session_{host.Address!.Port}", Names(browser, host.Address));
    }
}
