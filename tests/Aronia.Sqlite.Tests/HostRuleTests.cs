using Example.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Aronia.AspNetCore;
using Aronia.Assistant;
using Aronia.EntityFrameworkCore;
using Aronia.Hosting;
using Aronia.Operations;
using Aronia.Postgres;
using Aronia.Search.Vector;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>What a host with SQLite storage can't be or have, which it says at startup.</summary>
public sealed class HostRuleTests
{
    private const string Postgres = "Host=localhost;Database=none";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> RefusedAsync(Action<AroniaBuilder>? configure = null, params KeyValuePair<string, string?>[] settings)
    {
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await SqliteHost.StartAsync(configure, settings)).DisposeAsync());
        Assert.StartsWith("Aronia:", refused.Message, StringComparison.Ordinal);
        return refused.Message;
    }

    [Theory]
    [InlineData("production", "web", "jobs and backups would never run")]
    [InlineData("staging", "worker", "Set it to 'web,worker'")]
    public async Task Roles_that_leave_work_to_another_process_are_refused(string environment, string roles, string why) =>
        Assert.Contains(why, await RefusedAsync(null, new("Aronia:Environment", environment), new("Aronia:Roles", roles), new("Aronia:Identity:Issuer", "https://cms.example.com")), StringComparison.Ordinal);

    [Theory]
    [InlineData("production")]
    [InlineData("development")]
    public void A_site_only_host_is_refused_everywhere(string environment) =>
        Assert.Contains("a site-only host reads a database that another process manages",
            Assert.Throws<InvalidOperationException>(() => HostRules.Check(new SqliteStorageOptions { Path = "aronia.db" }, new HostInfo(environment, ["site"]), null)).Message, StringComparison.Ordinal);

    [Fact]
    public async Task A_path_that_is_served_is_refused()
    {
        var root = Directory.CreateTempSubdirectory("aronia-sqlite-").FullName;
        try
        {
            Assert.Contains("anyone could download it", await RefusedAsync(null, new("webroot", root), new("Aronia:Storage:Sqlite:Backup:Folder", Path.Combine(root, "backups"))),
                StringComparison.Ordinal);
            var database = Path.Combine(root, "aronia.db");
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SqliteHost.StartAsync(settings: [new("webroot", root)], path: database));
            Assert.Contains("the database", refused.Message, StringComparison.Ordinal);
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task One_storage_whichever_comes_first()
    {
        Assert.Contains("one storage", await RefusedAsync(cms => cms.UsePostgres(Postgres)), StringComparison.Ordinal);
        Assert.Contains("one storage", await RefusedAsync(cms => cms.UseSqlite("other.db")), StringComparison.Ordinal);
        var builder = WebApplication.CreateBuilder();
        var refused = Assert.Throws<InvalidOperationException>(() => builder.AddAronia(cms => cms.UsePostgres(Postgres).UseSqlite("aronia.db")));
        Assert.Contains("one storage", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Vector_search_needs_Postgres() =>
        Assert.Contains("needs Postgres with pgvector", await RefusedAsync(cms => cms.AddVectorSearch(o => (o.Provider, o.Model, o.Dimensions) = ("ollama", "words", 3))), StringComparison.Ordinal);

    private sealed class Reading(DbContextOptions<Reading> options) : DbContext(options);

    [Fact]
    public async Task The_Postgres_bridge_refuses_SQLite_storage()
    {
        await using var host = await SqliteHost.StartAsync(cms => cms.Services.AddDbContext<Reading>((sp, o) => o.UseNpgsql("Host=localhost", x => x.UseAronia(sp))));
        using var scope = host.Services.CreateScope();
        Assert.Contains("this host's storage is another", Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<Reading>()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_assistant_takes_the_sites_storage()
    {
        await using var host = await SqliteHost.StartAsync(cms => cms.AddAssistant(), settings:
        [
            new("Aronia:Assistant:Models:default:Protocol", "anthropic"),
            new("Aronia:Assistant:Models:default:Model", "some-model"),
            new("Aronia:Assistant:Models:default:ApiKey", "not-a-key"),
        ]);
        Assert.IsType<SqliteAssistantUsageStore>(host.Services.GetRequiredService<IAssistantUsageStore>());
        Assert.Null(host.Services.GetService<PostgresStorageOptions>());
    }

    [Fact]
    public async Task Options_come_from_configuration_and_then_from_code()
    {
        await using var host = await SqliteHost.StartAsync(sqlite: o => o.Backup.Keep = 3, settings:
        [
            new("Aronia:Storage:Sqlite:Durability", "Normal"),
            new("Aronia:Storage:Sqlite:MaxConnections", "4"),
            new("Aronia:Storage:Sqlite:LockTimeout", "00:00:05"),
            new("Aronia:Storage:Sqlite:Backup:Keep", "2"),
            new("Aronia:Storage:Sqlite:Path", "/not/this"),
        ]);
        var options = host.Services.GetRequiredService<IOptions<SqliteStorageOptions>>().Value;
        Assert.Equal((SqliteDurability.Normal, 4, TimeSpan.FromSeconds(5), 3, host.Path), (options.Durability, options.MaxConnections, options.LockTimeout, options.Backup.Keep, options.Path));
    }
}
