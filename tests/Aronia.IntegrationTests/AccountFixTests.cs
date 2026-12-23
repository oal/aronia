using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Users;
using Aronia.Storage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The identity throttles under requests at once, when an invitation stops working, reserved ids, and the sign-in pages' JSON.</summary>
public sealed partial class RemoteMcpTests
{
    [Fact]
    public async Task A_throttle_counts_attempts_made_at_once_one_by_one()
    {
        await using var setup = await StartAsync();
        var storage = setup.Host.Services.GetRequiredService<IStorage>();
        var now = setup.Host.Clock.GetUtcNow();
        async Task<int> HitAsync()
        {
            await using var session = await storage.BeginAsync(Ct);
            var count = await session.Identity.HitThrottleAsync("test:one", now, TimeSpan.FromHours(1), Ct);
            // Long enough that the others have asked too before this one's attempt is stored.
            await Task.Delay(20, Ct);
            await session.CommitAsync(Ct);
            return count;
        }
        var counts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(HitAsync, Ct)));
        Assert.Equal(Enumerable.Range(1, 12), counts.Order());

        // Another key isn't held up by one that is being counted.
        await using var first = await storage.BeginAsync(Ct);
        await first.Identity.HitThrottleAsync("test:two", now, TimeSpan.FromHours(1), Ct);
        if (!Aronia.TestStorage.SqliteTestStorage.Selected)
        {
            await using var second = await storage.BeginAsync(Ct);
            Assert.Equal(1, await second.Identity.HitThrottleAsync("test:three", now, TimeSpan.FromHours(1), Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
    }

    [Fact]
    public async Task Recovery_requests_and_password_attempts_made_at_once_keep_to_their_limits()
    {
        await using var setup = await StartAsync(extra: new() { ["Aronia:Identity:Passwords"] = "true", ["Aronia:Identity:Issuer"] = "https://cms.example.com" });
        var accounts = setup.Host.Services.GetRequiredService<UserAccounts>();

        async Task<string> TryAsync(Func<Task> work)
        {
            try
            {
                await work();
                return "ok";
            }
            catch (UserAccountException refused)
            {
                return refused.Reason;
            }
        }
        var asked = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => TryAsync(() => accounts.RequestRecoveryAsync("ola@example.com", "192.0.2.1", Ct)), Ct)));
        Assert.Equal(accounts.Options.RecoveriesPerIp, asked.Count(a => a == "ok"));
        Assert.Equal(accounts.Options.RecoveriesPerAddress, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.recovery_requests"));

        var tried = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => TryAsync(() => accounts.PasswordSignInAsync($"someone{i}@example.com", "not this one", "192.0.2.1", Ct)), Ct)));
        Assert.Equal(accounts.Options.PasswordAttemptsPerIp, tried.Count(a => a == "badPassword"));
        Assert.Equal(30 - accounts.Options.PasswordAttemptsPerIp, tried.Count(a => a == "throttled"));
    }

    [Fact]
    public async Task Registrations_made_at_once_keep_to_the_cap_of_unused_clients()
    {
        await using var setup = await StartAsync(extra: new()
        {
            ["Aronia:Identity:Registration:MaxUnused"] = "4", ["Aronia:Identity:Registration:MaxUnusedPerNetwork"] = "3", ["Aronia:Identity:Registration:PerIpPerHour"] = "100",
        });
        var server = setup.Host.Services.GetRequiredService<Aronia.Identity.AuthorizationServer>();
        async Task RegisterAsync(string ip)
        {
            try
            {
                await server.RegisterAsync(new JsonObject { ["client_name"] = "App", ["redirect_uris"] = new JsonArray("http://127.0.0.1/callback") }, ip, Ct);
            }
            catch (Aronia.Identity.OAuthException refused)
            {
                Assert.True(refused.Status is 429 or 503, refused.Message);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RegisterAsync("192.0.2.1"), Ct)));
        Assert.Equal(3, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.clients WHERE kind = 'dynamic'"));
        await Task.WhenAll(Enumerable.Range(2, 12).Select(i => Task.Run(() => RegisterAsync($"192.0.2.{i}"), Ct)));
        Assert.Equal(4, await Database.ScalarAsync(setup.Host, "SELECT count(*) FROM aronia.clients WHERE kind = 'dynamic'"));
    }
}
