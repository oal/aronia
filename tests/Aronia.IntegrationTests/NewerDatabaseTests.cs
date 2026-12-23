using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Hosting;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A host that starts on a Postgres database a newer version of Aronia has upgraded (docs/spec/02-architecture.md#rolling-back-aronia).
/// A site-only host's counterpart is in <c>SiteOnlyDatabaseTests</c>.
/// </summary>
public sealed class NewerDatabaseTests
{
    private const string OnPostgres = "Postgres' own record of its migrations; SQLite's counterpart is in Aronia.Sqlite.Tests (MigrationTests).";
    private const string Setting = "Aronia:Storage:AllowNewerDatabase";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task UpgradeAsync(AroniaTestHost host) =>
        Database.ExecuteAsync(host, "INSERT INTO aronia.system_migrations (version, name) VALUES (9998, '9998_one'), (9999, '9999_two')");

    [Fact]
    public async Task It_is_refused_before_anything_is_written()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await UpgradeAsync(host);
        // What a start writes: a migration it lacks, and the keys hosts share.
        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_migrations WHERE version < 9000");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_keys");

        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
        Assert.Contains("newer version of Aronia", refused.Message, StringComparison.Ordinal);
        Assert.Contains("9998_one, 9999_two", refused.Message, StringComparison.Ordinal);
        Assert.Contains("knows up to " + Postgres.Migrator.Migrations[^1].Name, refused.Message, StringComparison.Ordinal);
        Assert.Contains(Setting + " to true", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Aronia__Storage__AllowNewerDatabase=true", refused.Message, StringComparison.Ordinal);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_migrations WHERE version < 9000"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys"));
    }

    /// <summary>A database with the migrations the baseline was squashed from goes on, and one that lacks some is sent through the release that has them.</summary>
    [Fact]
    public async Task One_from_before_the_baseline_starts_only_with_all_it_was_squashed_from()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.system_migrations (version, name) VALUES (1, '0001_initial'), (20, '0020_search_snippets')");
        await using (await host.StartReplicaAsync())
        {
        }

        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_migrations WHERE version > 20");
        await Database.ExecuteAsync(host, "DELETE FROM aronia.system_keys");
        var refused = await Assert.ThrowsAsync<AroniaStartupException>(() => host.StartReplicaAsync());
        Assert.Contains("0020_search_snippets", refused.Message, StringComparison.Ordinal);
        Assert.Contains("Start Aronia 0.1.0-preview.19 on it first", refused.Message, StringComparison.Ordinal);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_migrations"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_keys"));
    }

    [Fact]
    public async Task With_the_setting_it_starts_and_status_says_so()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OnPostgres);
        await using var host = await Hosts.StartAsync();
        Assert.Null((await StatusAsync(host)).Json["storage"]);
        await UpgradeAsync(host);

        // The host that runs already goes on, and isn't asked again.
        Assert.Equal("systemSchema", (string?)(await StatusAsync(host)).Json["storage"]!["findings"]![0]!["check"]);

        await using var started = await host.StartReplicaAsync(new Dictionary<string, string?> { [Setting] = "true" });
        var finding = (await StatusAsync(started)).Json["storage"]!["findings"]!.AsArray().Single()!;
        Assert.Equal("warning", (string?)finding["status"]);
        Assert.Contains("9998_one, 9999_two", (string?)finding["message"], StringComparison.Ordinal);
        Assert.True(await started.Services.GetRequiredService<IStorage>().IsMigratedAsync(Ct));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.system_migrations WHERE version > 9000"));
    }

    private static async Task<Reply> StatusAsync(AroniaTestHost host) => (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK);
}
