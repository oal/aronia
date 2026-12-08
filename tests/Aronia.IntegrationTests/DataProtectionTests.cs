using Example.Model;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Aronia.Mcp;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The Data Protection key ring in the system schema (docs/spec/09-security.md): what one process protects, the next one reads.</summary>
public sealed class DataProtectionTests
{
    /// <summary>The OIDC sign-in's scheme (Aronia.Identity), whose state parameter is protected with the key ring.</summary>
    private const string OidcScheme = "aronia.oidc";

    [Fact]
    public async Task The_key_ring_survives_a_restart_so_an_oidc_state_from_before_it_still_validates()
    {
        await using var oidc = await FakeOidcProvider.StartAsync();
        var host = await AroniaTestHost.StartAsync<ExampleModel>(cms => cms.AddSite<MainSite>().AddMcp(), DateTimeOffset.UtcNow,
            new Dictionary<string, string?>(oidc.HostConfiguration));
        try
        {
            // What the OIDC handler puts in the state parameter when a sign-in starts (the correlation id among it).
            var properties = new AuthenticationProperties(new Dictionary<string, string?> { [".xsrf"] = "correlation-1" }) { RedirectUri = "/oauth/authorize?request=1" };
            var state = StateFormat(host).Protect(properties);
            var payload = host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("aronia.test").Protect("kept");
            Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.data_protection_keys") >= 1);

            host = await host.RestartAsync();

            var read = StateFormat(host).Unprotect(state);
            Assert.NotNull(read);
            Assert.Equal("/oauth/authorize?request=1", read.RedirectUri);
            Assert.Equal("correlation-1", read.Items[".xsrf"]);
            Assert.Equal("kept", host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("aronia.test").Unprotect(payload));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_host_that_chose_its_own_key_repository_keeps_it()
    {
        var folder = Directory.CreateTempSubdirectory("aronia-keys-");
        try
        {
            await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
            {
                cms.AddSite<Aronia.TestModel.MainSite>().AddSite<Aronia.TestModel.DocsSite>();
                cms.Services.AddDataProtection().PersistKeysToFileSystem(folder);
            });
            host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("aronia.test").Protect("elsewhere");
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.data_protection_keys"));
            Assert.NotEmpty(folder.GetFiles("key-*.xml"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Replicas_starting_together_against_an_empty_key_ring_create_one_key()
    {
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms => cms.AddSite<Aronia.TestModel.MainSite>().AddSite<Aronia.TestModel.DocsSite>());
        // Startup warmed the ring: one key before anything was protected.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.data_protection_keys"));

        // An empty ring again (a new database, as far as Data Protection can tell), then three replicas start at once.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.data_protection_keys");
        var replicas = await Task.WhenAll(host.StartReplicaAsync(), host.StartReplicaAsync(), host.StartReplicaAsync());
        try
        {
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.data_protection_keys"));
            // They protect with that one key: what one protects, another unprotects.
            var payloads = replicas.Select(r => r.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("aronia.test").Protect("shared")).ToList();
            for (var i = 0; i < replicas.Length; i++)
            {
                Assert.Equal("shared", replicas[(i + 1) % replicas.Length].Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("aronia.test").Unprotect(payloads[i]));
            }
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.data_protection_keys"));
        }
        finally
        {
            foreach (var replica in replicas)
            {
                await replica.DisposeAsync();
            }
        }
    }

    private static ISecureDataFormat<AuthenticationProperties> StateFormat(AroniaTestHost host) =>
        host.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcScheme).StateDataFormat;
}
