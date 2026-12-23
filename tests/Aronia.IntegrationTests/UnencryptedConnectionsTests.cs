using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.Blobs.Azure;
using Aronia.Blobs.S3;
using Aronia.Hosting;
using Aronia.Identity;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>The warning at startup about connections that go unencrypted outside a private network (docs/spec/09-security.md#unencrypted-connections).</summary>
public sealed class UnencryptedConnectionsTests
{
    private static readonly Dictionary<string, string?> Production = new()
    {
        ["Aronia:Environment"] = "production",
        ["Aronia:Authoring:DevelopmentToken"] = null,
        ["Aronia:Identity:Issuer"] = "https://cms.example.com/",
    };

    private static async Task<List<string>> WarningsAsync(Dictionary<string, string?> settings)
    {
        var logs = new CapturingLoggerProvider();
        await using var host = await AroniaTestHost.StartAsync<Aronia.TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddIdentity().AddAssistant();
            cms.Services.AddSingleton<ILoggerProvider>(logs);
        }, configuration: settings);
        return [.. logs.Entries.Where(e => e.Category.Contains("UnencryptedConnections", StringComparison.Ordinal)).Select(e => e.Message)];
    }

    [Fact]
    public async Task Connections_that_leave_the_private_network_unencrypted_are_named_in_one_warning()
    {
        var warning = Assert.Single(await WarningsAsync(new(Production)
        {
            ["Aronia:Sync:Sources:prod:Url"] = "http://user:hunter2@cms.example.org/base?key=hunter2",
            ["Aronia:Sync:Sources:prod:Token"] = "ars_hunter2",
            ["Aronia:Sync:Sources:nearby:Url"] = "http://staging:8080",
            ["Aronia:Sync:Sources:safe:Url"] = "https://safe.example.org",
            ["Aronia:Webhooks:Endpoints:site:Url"] = "http://hooks.example.net/revalidate",
            ["Aronia:Webhooks:Endpoints:site:Secret"] = "whsec_" + Convert.ToBase64String(new byte[32]),
            ["Aronia:Webhooks:Endpoints:site:AllowPrivateTargets"] = "true",
            ["Aronia:Email:From"] = "cms@example.com",
            ["Aronia:Email:Smtp:Host"] = "mail.example.com",
            ["Aronia:Email:Smtp:Security"] = "none",
            ["Aronia:Identity:Oidc:Authority"] = "http://login.example.com",
            ["Aronia:Identity:Oidc:ClientId"] = "cms",
            ["Aronia:Identity:Oidc:RequireHttpsMetadata"] = "false",
            ["Aronia:Assistant:Models:main:Protocol"] = "openai",
            ["Aronia:Assistant:Models:main:Endpoint"] = "http://models.example.com/v1",
            ["Aronia:Assistant:Models:main:Model"] = "test",
        }));
        Assert.Contains("Aronia:Sync:Sources:prod:Url (cms.example.org)", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Webhooks:Endpoints:site:Url (hooks.example.net)", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Email:Smtp:Security (mail.example.com)", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Identity:Oidc:Authority (login.example.com)", warning, StringComparison.Ordinal);
        Assert.Contains("Aronia:Assistant:Models:main:Endpoint (models.example.com)", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("staging", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("safe.example.org", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Development_and_private_connections_warn_of_nothing()
    {
        Assert.Empty(await WarningsAsync(new() { ["Aronia:Sync:Sources:prod:Url"] = "http://cms.example.org" }));
        Assert.Empty(await WarningsAsync(new(Production)
        {
            ["Aronia:Sync:Sources:prod:Url"] = "http://10.0.0.7:5180",
            ["Aronia:Email:From"] = "cms@example.com",
            ["Aronia:Email:Smtp:Host"] = "mailpit",
            ["Aronia:Email:Smtp:Security"] = "none",
        }));
    }

    [Theory]
    [InlineData("Host=db.example.com;Password=hunter2", "db.example.com")]
    [InlineData("Host=db.example.com;Password=hunter2;SSL Mode=Disable", "db.example.com")]
    [InlineData("Host=db.example.com;SSL Mode=Require", "")]
    [InlineData("Host=db.example.com;SSL Mode=VerifyFull", "")]
    [InlineData("Host=db1.example.com:5433,[2606:2800::1]:5432,db3.example.com", "db1.example.com 2606:2800::1 db3.example.com")]
    [InlineData("Host=/var/run/postgresql", "")]
    [InlineData("Host=@aronia", "")]
    public void A_postgres_connection_string_names_the_servers_it_may_reach_without_tls(string connectionString, string hosts) =>
        Assert.Equal(hosts, string.Join(' ', new PostgresConnections(new PostgresStorageOptions { ConnectionString = connectionString }).Find().Select(c => c.Host)));

    [Fact]
    public void Blob_stores_over_http_are_named()
    {
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddAroniaCore(cms => cms.AddContentModel<Aronia.TestModel.TestModel>().AddSite<MainSite>().UsePostgres("Host=localhost")
            .UseS3Blobs(s3 => s3.ServiceUrl = "http://s3.example.com")
            .UseAzureBlobs(azure => azure.ConnectionString = "DefaultEndpointsProtocol=http;AccountName=acme;AccountKey=aHVudGVyMg==;EndpointSuffix=core.windows.net"));
        using var provider = services.BuildServiceProvider();
        var found = provider.GetServices<IUnencryptedConnections>().SelectMany(c => c.Find()).Where(c => !PrivateHosts.IsPrivate(c.Host)).ToList();
        Assert.Equal([("Aronia:Blobs:S3:ServiceUrl", "s3.example.com"), ("Aronia:Blobs:Azure:ConnectionString", "acme.blob.core.windows.net")], found.Select(c => (c.Setting, c.Host)));
        Assert.All(found, c => Assert.True(c.SiteOnly));
    }

    [Fact]
    public async Task The_development_email_sender_stops_a_host_outside_development()
    {
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => WarningsAsync(new(Production) { ["Aronia:Email:Sender"] = "Development" }));
        Assert.Contains("Aronia:Email:Sender is development, but the environment isn't", refused.Message, StringComparison.Ordinal);
    }
}
