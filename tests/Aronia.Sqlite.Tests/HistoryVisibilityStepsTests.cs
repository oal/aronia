using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Aronia.Content;
using Aronia.Events;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Storage;

namespace Aronia.Sqlite.Tests;

/// <summary>
/// A site-limited reader's history and changeset list decide each changeset once and don't read every checkpoint, counted
/// in SQLite's virtual-machine steps at two sizes (as ManyPagesTests does).
/// </summary>
public sealed class HistoryVisibilityStepsTests(ITestOutputHelper output)
{
    private const string Marker = "SELECT 'before what is measured'";

    private const string ActorJson = "{\"kind\":\"user\",\"id\":\"someone\",\"client\":null}";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(int Rows, int Steps)> ListVersionsStepsAsync(SqliteHost host, Guid entry, int limit, ChangesetAudience audience)
    {
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        ManyPagesTests.Steps(read.Db);
        read.Db.List(Marker, r => r.GetString(0));
        var rows = await read.Content.ListVersionsAsync(entry, null, null, null, null, limit, Ct, audience);
        return (rows.Count, ManyPagesTests.Steps(read.Db).Values.Sum());
    }

    private static async Task<(int Rows, int Steps)> ListEventsStepsAsync(SqliteHost host, Guid entry, int limit, ChangesetAudience audience)
    {
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        ManyPagesTests.Steps(read.Db);
        read.Db.List(Marker, r => r.GetString(0));
        var rows = await read.Content.ListEntryEventsAsync(entry, null, limit, all: false, "someone", Ct, audience);
        return (rows.Count, ManyPagesTests.Steps(read.Db).Values.Sum());
    }

    private static async Task InsertHistoryAsync(SqliteHost host, Guid changeset, Guid entry, int count, int numberBase, int idBase)
    {
        await using var write = (SqliteSession)await host.Storage.BeginAsync(Ct);
        await write.BecomeWriterAsync(Ct);
        write.Db.Execute(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < " + count + ") " +
            "INSERT INTO versions (id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at, reason, note, visibility) " +
            "SELECT printf('01990000-0000-7000-8000-%012d', " + idBase + " + i), $1, '', " + numberBase + " + i, 'checkpoint', '{}', NULL, 'x', '[]', $2, $3, " +
            "printf('2027-01-01T%02d:%02d:%02d.0000000+00:00', (i / 3600) % 24, (i / 60) % 60, i % 60), 'save', NULL, NULL FROM n",
            Sql.Uuid(entry), Sql.Uuid(changeset), Sql.Text(ActorJson));
        write.Db.Execute(
            "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < " + count + ") " +
            "INSERT INTO events (id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at, tx_id) " +
            "SELECT printf('019a0000-0000-7000-8000-%012d', " + idBase + " + i), 'entry.draftSaved', 'draft', $1, $2, $3, '{}', '[]', " +
            "printf('2027-01-01T%02d:%02d:%02d.0000000+00:00', (i / 3600) % 24, (i / 60) % 60, i % 60), 0 FROM n",
            Sql.Uuid(entry), Sql.Uuid(changeset), Sql.Text(ActorJson));
        await write.CommitAsync(Ct);
    }

    [Fact]
    public async Task History_reads_decide_an_unseen_changeset_once_and_grow_with_the_rows_not_their_square()
    {
        const int Small = 200, Times = 4;
        await using var host = await SqliteHost.StartAsync();
        var audience = new ChangesetAudience(["other", ""], ActorKind.User, "other@example.com");
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Unseen" })).Id;
        await host.RunAsync(new UpdateEntry { Entry = new EntryRef(host.Home), Changeset = changeset, Set = new JsonObject { ["summary"] = "Changed" } });

        await InsertHistoryAsync(host, changeset, host.Home, Small, numberBase: 1000, idBase: 0);
        var fewVersions = await ListVersionsStepsAsync(host, host.Home, Small, audience);
        var fewEvents = await ListEventsStepsAsync(host, host.Home, Small, audience);

        await InsertHistoryAsync(host, changeset, host.Home, Small * (Times - 1), numberBase: 1000 + Small, idBase: 10_000);
        var manyVersions = await ListVersionsStepsAsync(host, host.Home, Small * Times, audience);
        var manyEvents = await ListEventsStepsAsync(host, host.Home, Small * Times, audience);

        Assert.True(fewVersions.Rows > 0 && fewEvents.Rows > 0);
        Assert.Equal((fewVersions.Rows, fewEvents.Rows), (manyVersions.Rows, manyEvents.Rows));
        // Four times the rows: quadratic would be sixteen times the steps; anything up to twice that is linear.
        Assert.True(manyVersions.Steps <= 8 * fewVersions.Steps, $"{manyVersions.Steps} steps for {Small * Times} versions, {fewVersions.Steps} for {Small}");
        Assert.True(manyEvents.Steps <= 8 * fewEvents.Steps, $"{manyEvents.Steps} steps for {Small * Times} events, {fewEvents.Steps} for {Small}");
    }

    [Fact]
    public async Task A_changeset_list_with_many_checkpoints_each_does_not_read_them()
    {
        const int Small = 200, Times = 4;
        await using var host = await SqliteHost.StartAsync();
        var audience = new ChangesetAudience(["other", ""], ActorKind.User, "other@example.com");
        var entries = new List<Guid>();
        var changesets = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            entries.Add(await host.PageAsync($"page-{i}"));
            changesets.Add((await host.RunAsync(new CreateChangeset { Title = $"Unseen {i}" })).Id);
            await host.RunAsync(new UpdateEntry { Entry = new EntryRef(entries[^1]), Changeset = changesets[^1], Set = new JsonObject { ["summary"] = "Changed" } });
        }
        async Task<int> ListStepsAsync(int count, int idBase)
        {
            await using (var write = (SqliteSession)await host.Storage.BeginAsync(Ct))
            {
                await write.BecomeWriterAsync(Ct);
                for (var i = 0; i < entries.Count; i++)
                {
                    write.Db.Execute(
                        "WITH RECURSIVE n(j) AS (SELECT 1 UNION ALL SELECT j + 1 FROM n WHERE j < " + count + ") " +
                        "INSERT INTO versions (id, entry_id, locale, number, kind, data, parent_id, schema_hash, parent_version_ids, changeset_id, actor, created_at, reason, note, visibility) " +
                        "SELECT printf('01990000-0000-7000-8000-%012d', " + (idBase + i * 100_000) + " + j), $1, '', " + (1000 + idBase / 10 + i * 10_000) + " + j, " +
                        "'checkpoint', '{}', NULL, 'x', '[]', $2, $3, " +
                        "printf('2027-01-01T%02d:%02d:%02d.0000000+00:00', (j / 3600) % 24, (j / 60) % 60, j % 60), 'save', NULL, NULL FROM n",
                        Sql.Uuid(entries[i]), Sql.Uuid(changesets[i]), Sql.Text(ActorJson));
                }
                await write.CommitAsync(Ct);
            }
            await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
            ManyPagesTests.Steps(read.Db);
            read.Db.List(Marker, r => r.GetString(0));
            var rows = await read.Content.ListChangesetsAsync(null, null, 50, Ct, null, new ChangesetListFilter { Audience = audience });
            Assert.Empty(rows);
            return ManyPagesTests.Steps(read.Db).Values.Sum();
        }

        var few = await ListStepsAsync(Small, 0);
        var many = await ListStepsAsync(Small * (Times - 1), 10_000);
        Assert.True(many <= few * 3 / 2, $"{many} steps with {Small * Times} checkpoints each, {few} with {Small}");
    }

    private static SqliteParameter[] ParametersOf(string sql)
    {
        var count = Regex.Matches(sql, @"\$(\d+)").Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
        return [.. Enumerable.Range(0, count).Select(_ => Sql.Text("[]"))];
    }

    [Fact]
    public async Task Event_list_for_a_limited_reader_materializes_seen_and_scans_in_proportion()
    {
        const int Small = 200, Times = 4;
        await using var host = await SqliteHost.StartAsync();
        var audience = new ChangesetAudience(["other", ""], ActorKind.User, "other@example.com");
        var unseen = (await host.RunAsync(new CreateChangeset { Title = "Unseen" })).Id;
        await host.RunAsync(new UpdateEntry { Entry = new EntryRef(host.Home), Changeset = unseen, Set = new JsonObject { ["summary"] = "Changed" } });

        async Task<(IReadOnlyList<EventListRow> Rows, int Steps, string Sql, List<string> Plan)> ReadAsync()
        {
            await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
            ManyPagesTests.Steps(read.Db);
            read.Db.List(Marker, r => r.GetString(0));
            var rows = await read.Content.ListEventsAsync(new EventListFilter { Audience = audience }, null, 10, Ct);
            var statements = ManyPagesTests.Steps(read.Db);
            var sql = statements.Keys.Single(s => !s.StartsWith("EXPLAIN", StringComparison.Ordinal)
                && s.Contains("SELECT ev.position", StringComparison.Ordinal) && s.Contains("ev.retention", StringComparison.Ordinal));
            var plan = read.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), ParametersOf(sql));
            return (rows, statements.Values.Sum(), sql, plan);
        }

        await InsertHistoryAsync(host, unseen, host.Home, Small, numberBase: 1000, idBase: 0);
        var few = await ReadAsync();
        Assert.DoesNotContain(few.Rows, e => e.ChangesetId == unseen || e.EntryId == host.Home);
        Assert.Contains("MATERIALIZE seen", string.Join("\n", few.Plan), StringComparison.Ordinal);

        await InsertHistoryAsync(host, unseen, host.Home, Small * (Times - 1), numberBase: 1000 + Small, idBase: 10_000);
        var many = await ReadAsync();
        output.WriteLine($"SQLite limited reader: {few.Rows.Count} rows in {few.Steps} steps for {Small} hidden events, {many.Rows.Count} rows in {many.Steps} steps for {Small * Times}");
        Assert.Equal(few.Rows.Count, many.Rows.Count);
        Assert.DoesNotContain(many.Rows, e => e.ChangesetId == unseen || e.EntryId == host.Home);
        Assert.True(many.Steps <= 8 * few.Steps, $"{many.Steps} steps for {Small * Times} events, {few.Steps} for {Small}");
    }

    [Fact]
    public async Task Event_list_uses_the_changeset_and_client_indexes()
    {
        await using var host = await SqliteHost.StartAsync();
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Indexed" })).Id;
        await host.RunAsync(new UpdateEntry { Entry = new EntryRef(host.Home), Changeset = changeset, Set = new JsonObject { ["summary"] = "Changed" } });

        async Task<List<string>> PlanAsync(EventListFilter filter, string marker)
        {
            await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
            ManyPagesTests.Steps(read.Db);
            await read.Content.ListEventsAsync(filter, null, 10, Ct);
            var sql = ManyPagesTests.Steps(read.Db).Keys.Single(s => s.Contains("SELECT ev.position", StringComparison.Ordinal) && s.Contains(marker, StringComparison.Ordinal));
            return read.Db.List("EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), ParametersOf(sql));
        }

        var changesetPlan = await PlanAsync(new EventListFilter { Changeset = changeset }, "ev.changeset_id =");
        output.WriteLine("SQLite changeset filter plan:\n" + string.Join("\n", changesetPlan));
        Assert.Contains("events_changeset", string.Join("\n", changesetPlan), StringComparison.Ordinal);
        var clientPlan = await PlanAsync(new EventListFilter { Client = "aronia-assistant" }, "substr(ev.actor ->> 'client'");
        output.WriteLine("SQLite client filter plan:\n" + string.Join("\n", clientPlan));
        Assert.Contains("events_client", string.Join("\n", clientPlan), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_history_queries_materialize_changesets_and_use_the_published_index()
    {
        await using var host = await SqliteHost.StartAsync();
        var audience = new ChangesetAudience(["other", ""], ActorKind.User, "other@example.com");
        var changeset = (await host.RunAsync(new CreateChangeset { Title = "Unseen" })).Id;
        await host.RunAsync(new UpdateEntry { Entry = new EntryRef(host.Home), Changeset = changeset, Set = new JsonObject { ["summary"] = "Changed" } });
        await using var read = (SqliteSession)await host.Storage.BeginReadAsync(Ct);
        var versions = await read.Content.ListVersionsAsync(host.Home, null, null, null, null, 10, Ct, audience);
        Assert.NotEmpty(versions);
        var events = await read.Content.ListEntryEventsAsync(host.Home, null, 10, all: false, "someone", Ct, audience);
        Assert.NotEmpty(events);
        var statements = ManyPagesTests.Steps(read.Db).Keys.ToList();
        var versionSql = statements.Single(sql => sql.Contains("WITH candidate_changesets", StringComparison.Ordinal) && sql.Contains("SELECT id, entry_id, locale, number", StringComparison.Ordinal));
        var eventSql = statements.Single(sql => sql.Contains("WITH candidate_changesets", StringComparison.Ordinal) && sql.Contains("SELECT ev.position", StringComparison.Ordinal));
        var versionPlan = read.Db.List("EXPLAIN QUERY PLAN " + versionSql, r => r.GetString(3), [.. Enumerable.Range(0, 5).Select(_ => Sql.Text("[]"))]);
        var eventPlan = read.Db.List("EXPLAIN QUERY PLAN " + eventSql, r => r.GetString(3), [.. Enumerable.Range(0, 8).Select(_ => Sql.Text("[]"))]);
        foreach (var plan in new[] { versionPlan, eventPlan })
        {
            var text = string.Join("\n", plan);
            Assert.Contains("MATERIALIZE candidate_changesets", text, StringComparison.Ordinal);
            Assert.Contains("MATERIALIZE seen", text, StringComparison.Ordinal);
            Assert.Contains("versions_published_changeset", text, StringComparison.Ordinal);
        }
    }
}
