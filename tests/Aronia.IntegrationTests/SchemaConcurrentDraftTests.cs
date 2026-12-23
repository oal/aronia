using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Postgres;
using Aronia.Storage;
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
        await HoldAsync(host, transaction, held);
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

    private static JsonNode TextField(string key) => JsonNode.Parse($$"""
        { "key": "{{key}}", "kind": "text", "format": null, "required": false, "nullable": true, "localized": false, "default": null, "constraints": {}, "builtIn": false }
        """)!;

    private static long LockKey(AroniaTestHost host, string entry) =>
        PostgresContentStore.EntryLockKey($"aronia:{new NpgsqlConnectionStringBuilder(host.ConnectionString).SearchPath?.Split(',')[0] ?? "aronia"}:", Guid.Parse(entry));

    /// <summary>Locks an entry as a plan does, until the transaction ends.</summary>
    private static async Task HoldAsync(AroniaTestHost host, NpgsqlTransaction transaction, string entry)
    {
        await using var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({LockKey(host, entry)})", transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>
    /// Applies a plan that removes nothing when it is judged, with <paramref name="made"/> made on a host of the older model once it was: the plan waits first
    /// for an entry it locks to be judged by, then for one made while it did, which it locks before it writes.
    /// </summary>
    private static async Task<(Reply Applied, string Made)> ApplyWhileMakingAsync(AroniaTestHost host, Action<JsonObject> older, JsonObject apply, JsonObject there, JsonObject between, JsonObject made)
    {
        // A draft written on the older host has every field of its, so the first is written without the one that goes, unless its type goes too.
        var removed = (string?)there["type"] == "badge";
        var first = removed ? "" : await Entries.CreateAsync(host, there);
        await SchemaPlanTests.PretendAppliedAsync(host, older);
        await using var replica = await RunningHostTests.Versioned.StartAsync(host, "sha256:older", older);
        if (removed)
        {
            first = await Entries.CreateAsync(replica, there);
            (await replica.Authoring.PostConfirmed($"entries/{first}/delete")).Expect(HttpStatusCode.OK);
        }
        await using var one = new NpgsqlConnection(host.ConnectionString);
        await using var two = new NpgsqlConnection(host.ConnectionString);
        await one.OpenAsync(Ct);
        await two.OpenAsync(Ct);
        await using var judging = await one.BeginTransactionAsync(Ct);
        await using var writing = await two.BeginTransactionAsync(Ct);
        await HoldAsync(host, judging, first);
        var applying = host.Authoring.PostJson("schema/apply", apply);
        async Task WaitsForAsync(string entry)
        {
            const string waiting = """
                SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                AND ((classid::bigint << 32) | objid::bigint) = $1
                """;
            for (var i = 0; i < 400 && await Database.ScalarAsync(host, waiting, LockKey(host, entry)) == 0; i++)
            {
                await Task.Delay(25, Ct);
            }
            Assert.False(applying.IsCompleted, "the plan didn't wait for the entry's lock: " + (applying.IsCompleted ? (await applying).Json.ToJsonString() : ""));
        }
        await WaitsForAsync(first);
        // Nothing to remove from this one: the plan is judged after it was made.
        var second = await Entries.CreateAsync(replica, between);
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = data - 'pseudonym' WHERE entry_id = $1", Guid.Parse(second));
        if (removed)
        {
            // As deleting it leaves it, which waits for the plan's publish lock.
            await Database.ExecuteAsync(host, "UPDATE aronia.entries SET lifecycle = 'deleted' WHERE id = $1", Guid.Parse(second));
        }
        await HoldAsync(host, writing, second);
        await judging.CommitAsync(Ct);
        await WaitsForAsync(second);
        var last = await Entries.CreateAsync(replica, made);
        await writing.CommitAsync(Ct);
        return (await applying, last);
    }

    private static JsonObject AuthorWith(string name, string? pseudonym = null) => Entries.Author(name).With("fields", pseudonym is null
        ? new JsonObject { ["name"] = name } : new JsonObject { ["name"] = name, ["pseudonym"] = pseudonym });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_value_of_an_entry_made_after_the_plan_was_judged_counts_too(bool allowed)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OneWriter);
        await using var host = await StartAsync();
        var (applied, author) = await ApplyWhileMakingAsync(host, AddPseudonym, allowed ? new JsonObject { ["allowDestructive"] = true } : new JsonObject(),
            AuthorWith("Kari"), AuthorWith("Ada"), AuthorWith("Grace", "Amazing"));
        var kept = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND data ->> 'pseudonym' = 'Amazing'", Guid.Parse(author));
        if (allowed)
        {
            var step = applied.Expect(HttpStatusCode.OK).Json["plan"]!["steps"]!.AsArray().Single(s => (string?)s!["field"] == "pseudonym")!;
            Assert.True((bool)step["destructive"]!, "the plan says what it removed");
            Assert.Equal(0, kept);
        }
        else
        {
            applied.Problem(HttpStatusCode.PreconditionRequired, "needs_confirmation", "destructiveSteps");
            Assert.Equal(1, kept);
        }
    }

    [Fact]
    public async Task A_value_inside_a_component_of_an_entry_made_after_the_plan_was_judged_counts_too()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OneWriter);
        await using var host = await StartAsync();
        static JsonObject Note(string heading, params JsonNode[] sections) =>
            new() { ["type"] = "note", ["locale"] = "en", ["fields"] = new JsonObject { ["heading"] = heading, ["sections"] = new JsonArray(sections) } };
        var (applied, note) = await ApplyWhileMakingAsync(host, m => SchemaPlanTests.Type(m, "hero")["fields"]!.AsArray().Add(TextField("overline")), new JsonObject(),
            Note("One"), Note("Two"), Note("Three", new JsonObject { ["type"] = "hero", ["fields"] = new JsonObject { ["headline"] = "Read on", ["overline"] = "New" } }));
        applied.Problem(HttpStatusCode.PreconditionRequired, "needs_confirmation", "destructiveSteps");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1 AND data::text LIKE '%overline%'", Guid.Parse(note)));
    }

    [Fact]
    public async Task An_entry_of_a_removed_type_made_after_the_plan_was_judged_stops_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, OneWriter);
        await using var host = await StartAsync();
        static void AddBadge(JsonObject manifest)
        {
            var badge = SchemaPlanTests.Type(manifest, "tag").DeepClone().AsObject();
            badge["key"] = "badge";
            badge["name"] = "Badge";
            badge.Remove("renamedFrom");
            manifest["types"]!.AsArray().Add(badge);
        }
        static JsonObject Badge(string name) => new() { ["type"] = "badge", ["locale"] = "en", ["fields"] = new JsonObject { ["label"] = name } };
        // Allowed, since the first one is deleted and goes: what isn't deleted is never removed.
        var (applied, badge) = await ApplyWhileMakingAsync(host, AddBadge, new JsonObject { ["allowDestructive"] = true }, Badge("One"), Badge("Two"), Badge("Three"));
        applied.Problem(HttpStatusCode.BadRequest, "usage", "notSupported");
        Assert.NotEqual(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE entry_id = $1", Guid.Parse(badge)));
    }

    /// <summary>What a removal says it removed is what it found itself, on both storages: a plan compares it with what it was judged by.</summary>
    [Fact]
    public async Task A_removal_names_the_entries_it_removed_something_from()
    {
        await using var host = await StartAsync();
        var with = Guid.Parse(await Entries.CreateAsync(host, Entries.Author("Kari")));
        var without = Guid.Parse(await Entries.CreateAsync(host, Entries.Author("Ada")));
        await Database.ExecuteAsync(host, "UPDATE aronia.drafts SET data = jsonb_set(data, '{pseudonym}', '\"K\"') WHERE entry_id = $1", with);
        await using var session = await host.Services.GetRequiredService<IStorage>().BeginAsync(null, Ct);
        Assert.Equal([with], (await session.Content.PruneFieldAsync("author", "pseudonym", Ct)).Distinct());
        Assert.Empty(await session.Content.PruneFieldAsync("author", "pseudonym", Ct));
        Assert.Equal(new[] { with, without }.Order(), (await session.Content.PruneTypeAsync("author", Ct)).Distinct().Order());
        Assert.Empty(await session.Content.PruneTypeAsync("author", Ct));
        await session.RollbackAsync(Ct);
    }
}
