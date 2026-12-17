using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>Every way to get a credential, raced by the person being disabled: nothing they got works afterwards, and no answer is a 500.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task Sign_ins_refreshes_and_device_approvals_racing_a_disable_leave_nothing_that_works()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Access:Grants:ola@example.com:Roles:0"] = "editor" });
        var host = setup.Host;
        using var reviewer = await ReviewerAsync(setup);
        var issued = new ConcurrentBag<string>();
        var answers = new ConcurrentBag<(string What, int Status)>();
        using var stop = new CancellationTokenSource();

        void Got(string what, HttpStatusCode status, JsonObject body)
        {
            answers.Add((what, (int)status));
            if ((string?)body["access_token"] is { } token)
            {
                issued.Add(token);
            }
        }
        // Each worker asks again and again, before the person is disabled and after.
        Task Worker(string what, Func<Task> work) => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await work();
                }
                catch (SignInBrowserException refused)
                {
                    answers.Add((what, refused.Status));
                }
            }
        }, Ct);

        // One passkey in a browser per sign-in: a browser disposes its passkey, so they go together at the end.
        var browsers = new ConcurrentBag<SignInBrowser>();
        SignInBrowser Browser()
        {
            var browser = new SignInBrowser(reviewer.Passkey);
            browsers.Add(browser);
            return browser;
        }
        async Task SignInAsync()
        {
            var browser = Browser();
            var (url, verifier, _) = AuthorizeUrl(setup, scope: "content:read content:write");
            var back = await browser.AuthorizeAsync(url, new Uri(setup.RedirectUri), cancellationToken: Ct);
            if (back.Query.Contains("code=", StringComparison.Ordinal))
            {
                var (status, tokens) = await TokenAsync(setup, new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = Param(back, "code"), ["redirect_uri"] = setup.RedirectUri, ["client_id"] = setup.ClientId, ["code_verifier"] = verifier,
                });
                Got("code", status, tokens);
                for (var i = 0; i < 3 && (string?)tokens["refresh_token"] is { } refresh; i++)
                {
                    (status, tokens) = await TokenAsync(setup, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = setup.ClientId });
                    Got("refresh", status, tokens);
                }
            }
        }
        async Task DeviceSignInAsync()
        {
            var cli = host.Address!.ToString().TrimEnd('/') + "/oauth/clients/aronia-cli";
            // More device sign-ins than one address may start.
            await Database.ExecuteAsync(host, "DELETE FROM aronia.throttle_hits");
            var (_, device) = await DeviceAsync(setup, "/oauth/device_authorization", new() { ["client_id"] = cli, ["scope"] = "content:read content:write" });
            var browser = Browser();
            await browser.ApproveDeviceAsync(new Uri((string)device["verification_uri_complete"]!), cancellationToken: Ct);
            var (status, tokens) = await TokenAsync(setup, new()
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = (string)device["device_code"]!, ["client_id"] = cli,
            });
            Got("device", status, tokens);
        }
        var workers = new[]
        {
            Worker("sign-in", SignInAsync), Worker("sign-in", SignInAsync), Worker("device", DeviceSignInAsync),
            Worker("session token", async () => Got("session token", HttpStatusCode.OK, await reviewer.SessionTokenAsync(host.Address!, Ct))),
        };
        while (!new[] { "code", "refresh", "device", "session token" }.All(what => answers.Any(a => a == (what, 200))))
        {
            Assert.DoesNotContain(workers, w => w.IsCompleted);
            await Task.Delay(5, Ct);
        }

        (await host.Authoring.PostJson("users/ola@example.com/disable")).Expect(HttpStatusCode.OK);
        await Task.Delay(300, Ct);
        await stop.CancelAsync();
        await Task.WhenAll(workers);

        foreach (var browser in browsers)
        {
            browser.Dispose();
        }

        Assert.All(answers, a => Assert.True(a.Status is < 500 or 503, $"{a.What}: {a.Status}"));
        foreach (var token in issued)
        {
            using var client = host.CreateAuthoringClient(token);
            (await client.GetJson("access")).Expect(HttpStatusCode.Unauthorized);
        }
        Assert.Equal(0, await CountAsync(setup, "SELECT count(*) FROM aronia.user_sessions WHERE user_id = 'ola@example.com' AND revoked_at IS NULL"));
    }
}
