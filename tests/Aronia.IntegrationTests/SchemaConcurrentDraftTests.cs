using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Aronia.Postgres;
using Aronia.Testing;
using Aronia.TestStorage;

namespace Aronia.IntegrationTests;

/// <summary>
/// A plan is judged by what is stored when it writes (docs/spec/04-schema.md#applying-plans): a draft written on a host of the
/// older model while the plan waits for its entries counts, though the first look found nothing.
/// </summary>
public sealed class SchemaConcurrentDraftTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void AddPseudonym(JsonObject manifest) => SchemaPlanTests.Type(manifest, "author")["fields"]!.AsArray().Add(JsonNode.Parse(
        """{ "key": "pseudonym", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }""")!);

    /// <summary>Applies the plan that removes a field nobody uses, with <paramref name="meanwhile"/> done on a host that has it, after the plan was judged and before it writes.</summary>
    private static async Task<(Reply Applied, string Author)> ApplyWhileAsync(AroniaTestHost host, JsonObject apply, Func<AroniaTestHost, string, Task> meanwhile)
    {
        // The plan locks its entries in the order of their ids: held at the first one, it has none of the others.
        var ids = new[] { await Entries.CreateAsync(host, Entries.Author("Kari")), await Entries.CreateAsync(host, Entries.Author("Ada")) }.Order(StringComparer.Ordinal).ToList();
        var (held, author) = (ids[0], ids[1]);
        await SchemaPlanTests.PretendAppliedAsync(host, AddPseudonym);
        await using var older = await RunningHostTests.Versioned.StartAsync(host, "sha256:older", AddPseudonym);
        var plan = (await host.Authoring.GetJson("schema/plan")).Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray();
        Assert.Contains(plan, s => (string?)s!["field"] == "pseudonym" && !(bool)s["destructive"]!);

        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var schema = new NpgsqlConnectionStringBuilder(host.ConnectionString).SearchPath?.Split(',')[0] ?? "aronia";
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({PostgresContentStore.EntryLockKey($"aronia:{schema}:", Guid.Parse(held))})", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        var applying = host.Authoring.PostJson("schema/apply", apply);
        for (var i = 0; i < 200 && await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") == 0; i++)
        {
            await Task.Delay(25, Ct);
        }
        Assert.False(applying.IsCompleted, "the plan didn't wait for the entry's lock: " + (applying.IsCompleted ? (await applying).Json.ToJsonString() : ""));
        await meanwhile(older, author);
        await transaction.CommitAsync(Ct);
        return (await applying, author);
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<RunningHostTests.Versioned>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>());

    private static async Task NameAsync(AroniaTestHost older, string author) =>
        (await older.Authoring.PatchJson($"entries/{author}", new JsonObject { ["set"] = new JsonObject { ["pseudonym"] = "Countess" } })).Expect(HttpStatusCode.OK);

    private const string OneWriter = "Two writers at once: on SQLite the plan is the only writer from its first look on (AcquirePublishLockAsync), so no draft can come between.";

    [Fact]
    public async Task A_value_drafted_after_the_first_look_isnt_removed_without_allowing_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OneWriter);
        await using var host = await StartAsync();
        var (applied, author) = await ApplyWhileAsync(host, new JsonObject(), NameAsync);
        applied.Problem(HttpStatusCode.PreconditionRequired, "needs_confirmation", "destructiveSteps");
        Assert.Equal("Countess", await Database.ScalarTextAsync(host, "SELECT data->>'pseudonym' FROM aronia.drafts WHERE entry_id = $1 AND data ? 'pseudonym'", Guid.Parse(author)));
    }

    [Fact]
    public async Task Where_removing_is_allowed_or_nothing_was_drafted_the_plan_goes_on()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OneWriter);
        await using (var host = await StartAsync())
        {
            var (applied, author) = await ApplyWhileAsync(host, new JsonObject { ["allowDestructive"] = true }, NameAsync);
            var step = applied.Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray().Single(s => (string?)s!["field"] == "pseudonym")!;
            Assert.True((bool)step["destructive"]!, "the plan says what it removed");
            Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND data ? 'pseudonym'", Guid.Parse(author)));
        }
        await using (var host = await StartAsync())
        {
            var (applied, _) = await ApplyWhileAsync(host, new JsonObject(), (older, _) =>
                Entries.CreateAsync(older, new JsonObject { ["type"] = "hero", ["locale"] = "en", ["fields"] = new JsonObject { ["headline"] = "Read on" } }));
            applied.Expect(HttpStatusCode.OK);
        }
    }
}
