using System.Diagnostics;
using Aronia.Operations;
using Aronia.Operations.Schema;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aronia.IntegrationTests;

/// <summary>What a start does to a database that has the model already: it looks, and writes only what isn't as the model says.</summary>
public sealed class SchemaUpToDateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<SchemaApplyResult> ApplyAsync(AroniaTestHost host) => host.Executor.ExecuteAsync(new ApplySchema(), new ExecutionOptions(Actor.System), Ct);

    private static async Task<string> StoredAsync(AroniaTestHost host)
    {
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        var stored = await session.Schema.GetStoredSitesAsync(Ct);
        return string.Join('\n', stored.Sites.OrderBy(s => s.Id, StringComparer.Ordinal).Select(s => $"{s.Id} {s.ConfigHash} {s.DefaultLocale} {s.Ordinal}")
            .Append(string.Join(',', stored.Locales.Order(StringComparer.Ordinal))).Append(string.Join(',', stored.TreeTypes.Order(StringComparer.Ordinal))));
    }

    [Fact]
    public async Task An_applied_model_is_seen_without_the_schema_lock_and_without_a_write()
    {
        await using var host = await Hosts.StartAsync();
        var database = host.ConnectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase) ? new NpgsqlConnectionStringBuilder(host.ConnectionString).Database : null;
        var sql = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (database is not null && ((activity.GetTagItem("db.namespace") ?? activity.GetTagItem("db.name")) as string)?.Split('|')[0] == database)
                {
                    sql.Enqueue((activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string ?? "");
                }
            },
        };
        // Another host's plan holds the lock, which on SQLite is the right to write: a write here would wait for it.
        await using var other = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
        await other.Schema.AcquireSchemaLockAsync(null, Ct);
        ActivitySource.AddActivityListener(listener);

        var result = await ApplyAsync(host).WaitAsync(TimeSpan.FromSeconds(4), Ct);

        Assert.False(result.Applied);
        Assert.True(result.Plan.IsEmpty);
        if (database is not null)
        {
            Assert.NotEmpty(sql);
            Assert.DoesNotContain(sql, s => s.Contains("INSERT", StringComparison.Ordinal) || s.Contains("UPDATE", StringComparison.Ordinal) || s.Contains("DELETE", StringComparison.Ordinal)
                || s.Contains("advisory", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_start_makes_a_missing_index_again()
    {
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, "DROP INDEX aronia.\"aronia_f_article_publishedOn\"");
        await using var restarted = await host.RestartAsync();
        await using var session = await restarted.Services.GetRequiredService<IStorage>().BeginReadAsync(Ct);
        Assert.Contains("aronia_f_article_publishedOn", await session.Schema.GetFieldIndexesAsync(Ct));
    }

    [Theory]
    [InlineData("UPDATE aronia.sites SET default_locale = 'nb' WHERE id = 'docs'")]
    [InlineData("UPDATE aronia.sites SET config_hash = 'other' WHERE id = 'docs'")]
    [InlineData("UPDATE aronia.sites SET ordinal = NULL WHERE id = 'docs'")]
    [InlineData("DELETE FROM aronia.sites WHERE id = 'docs'")]
    [InlineData("DELETE FROM aronia.locales WHERE code = 'nb'")]
    [InlineData("DELETE FROM aronia.tree_types WHERE type = 'article'")]
    [InlineData("INSERT INTO aronia.tree_types (type) VALUES ('author')")]
    public async Task A_start_puts_back_a_site_locale_or_tree_type_that_drifted(string drift)
    {
        await using var host = await Hosts.StartAsync();
        var expected = await StoredAsync(host);
        await Database.ExecuteAsync(host, drift);
        Assert.NotEqual(expected, await StoredAsync(host));
        await using var restarted = await host.RestartAsync();
        Assert.Equal(expected, await StoredAsync(restarted));
    }

    [Fact]
    public async Task A_site_the_model_no_longer_has_keeps_its_row_without_a_place()
    {
        await using var host = await Hosts.StartAsync();
        await Database.ExecuteAsync(host, "INSERT INTO aronia.sites (id, config_hash, updated_at, default_locale, ordinal) SELECT 'gone', config_hash, updated_at, default_locale, 9 FROM aronia.sites WHERE id = 'docs'");
        await using var restarted = await host.RestartAsync();
        Assert.Contains("gone ", await StoredAsync(restarted));
        Assert.Equal(1, await Database.ScalarAsync(restarted, "SELECT count(*) FROM aronia.sites WHERE id = 'gone' AND ordinal IS NULL"));
    }
}
