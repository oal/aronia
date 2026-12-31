using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Content;
using Aronia.Postgres;
using Aronia.TestStorage;
using Aronia.Events;
using Aronia.Identity;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>
/// events.list (docs/spec/10-platform.md#event-log, docs/spec/09-security.md#audit): the event log, newest first, with
/// its filters, paging, visibility for a limited reader and permissions, on both storages.
/// </summary>
public sealed class EventListTests(ITestOutputHelper output)
{
    private const string Writer = "writer@example.com";
    private const string Other = "other@example.com";
    private const string Viewer = "viewer@example.com";
    private const string Auditor = "auditor@example.com";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> Configuration = new()
    {
        [$"Aronia:Access:Grants:{Writer}:Roles:0"] = "editor",
        [$"Aronia:Access:Grants:{Other}:Roles:0"] = "editor",
        [$"Aronia:Access:Grants:{Viewer}:Roles:0"] = "viewer",
        ["Aronia:Access:Roles:auditor:0"] = "content.read",
        ["Aronia:Access:Roles:auditor:1"] = "audit.read",
        [$"Aronia:Access:Grants:{Auditor}:Roles:0"] = "auditor",
    };

    private static async Task<AroniaTestHost> StartAsync()
    {
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(),
            configuration: Configuration);
        var now = host.Clock.GetUtcNow();
        foreach (var (id, name) in new[] { (Writer, "Kari Nordmann"), (Other, "Ola Nordmann"), (Viewer, "Per"), (Auditor, "Aud Larsen") })
        {
            await Database.ExecuteAsync(host, "INSERT INTO aronia.users (id, email, name, created_at) VALUES ($1, $1, $2, $3)", id, name, now);
        }
        return host;
    }

    private static Actor ActorFor(AroniaTestHost host, string user, string? client = null, params string[] scopes)
    {
        var access = host.Services.GetRequiredService<AccessOptions>();
        return Actor.ForUser(user, access, scopes.Length == 0 ? ["admin"] : scopes, client);
    }

    private sealed record Seeded(Guid Page, Guid Changeset)
    {
        /// <summary>The six calls' events after the startup's own; creating an entry writes a draft first.</summary>
        public IReadOnlyList<string> Types => ["operation.refused", "token.created", "changeset.created", "entry.published", "entry.draftSaved", "entry.draftSaved", "entry.created"];
    }

    /// <summary>Six events made by three kinds of actor: a person through a client, another through the assistant's client, the host itself and a refusal.</summary>
    private static async Task<(Seeded Seeded, DateTimeOffset AfterPublish)> SeedAsync(AroniaTestHost host)
    {
        var writer = ActorFor(host, Writer, "aronia-cli");
        var other = ActorFor(host, Other, "aronia-assistant");
        var viewer = ActorFor(host, Viewer);
        var page = (await host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Fields = new JsonObject { ["slug"] = "events", ["heading"] = "Events", ["publishedOn"] = "2027-03-01" },
        }, new ExecutionOptions(writer), Ct)).Entry.Id;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.Executor.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(page),
            Set = new JsonObject { ["heading"] = "Events, edited" },
        }, new ExecutionOptions(other), Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.Executor.ExecuteAsync(new PublishEntry { Entry = new EntryRef(page) }, new ExecutionOptions(writer), Ct);
        var afterPublish = host.Clock.GetUtcNow();
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        var changeset = (await host.Executor.ExecuteAsync(new CreateChangeset { Title = "Event list" }, new ExecutionOptions(host.Actor), Ct)).Id;
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await host.Executor.ExecuteAsync(new CreateToken { Name = "Event reader", Scopes = ["content:read"] }, new ExecutionOptions(host.Actor), Ct);
        host.Clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<ProblemException>(() => host.Executor.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(page),
            Set = new JsonObject { ["heading"] = "Not allowed" },
        }, new ExecutionOptions(viewer), Ct));
        return (new Seeded(page, changeset), afterPublish);
    }

    private static List<string> Types(EventList list) => [.. list.Items.Select(e => e.Type)];

    private static async Task<EventList> ListAsync(AroniaTestHost host, ListEvents op, Actor? actor = null)
    {
        actor ??= host.Actor;
        return await host.Executor.ExecuteAsync(op, new ExecutionOptions(actor), Ct);
    }

    [Fact]
    public async Task Filters_combine_and_pages_follow_position_newest_first()
    {
        await using var host = await StartAsync();
        var (seeded, afterPublish) = await SeedAsync(host);

        var all = await ListAsync(host, new ListEvents { Limit = 100 });
        Assert.Equal(seeded.Types, Types(all).Take(seeded.Types.Count));
        Assert.Equal("schema.applied", Types(all)[^1]);
        Assert.Null(all.Next);
        // Newest first, and every event has its type, retention and payload.
        Assert.All(all.Items, e => Assert.False(string.IsNullOrEmpty(e.Type)));
        Assert.Equal("audit", all.Items[0].Retention.ToString().ToLowerInvariant());

        // One filter at a time.
        Assert.Equal(["entry.published", "entry.draftSaved", "entry.draftSaved", "entry.created"], Types(await ListAsync(host, new ListEvents { Type = "entry.*", Limit = 100 })));
        Assert.Equal(["entry.draftSaved", "entry.draftSaved"], Types(await ListAsync(host, new ListEvents { Type = "entry.draftSaved" })));
        Assert.Equal(Types(all), Types(await ListAsync(host, new ListEvents { Type = "*", Limit = 100 })));
        Assert.Empty(Types(await ListAsync(host, new ListEvents { Type = "nobody.did" })));
        Assert.Equal(["entry.draftSaved"], Types(await ListAsync(host, new ListEvents { Actor = Other })));
        Assert.Equal(["token.created", "changeset.created"],
            Types(await ListAsync(host, new ListEvents { Actor = "me", Limit = 100 })));
        Assert.Equal(["entry.draftSaved"], Types(await ListAsync(host, new ListEvents { Client = "aronia-assistant" })));
        Assert.Equal(["operation.refused", "entry.published", "entry.draftSaved", "entry.draftSaved", "entry.created"],
            Types(await ListAsync(host, new ListEvents { Entry = seeded.Page, Limit = 100 })));
        Assert.Equal(["changeset.created"], Types(await ListAsync(host, new ListEvents { Changeset = seeded.Changeset })));
        Assert.Equal(["operation.refused", "token.created", "changeset.created", "entry.published"],
            Types(await ListAsync(host, new ListEvents { Since = afterPublish, Limit = 100 })));
        Assert.Empty(Types(await ListAsync(host, new ListEvents { Entry = Guid.CreateVersion7() })));
        Assert.Empty(Types(await ListAsync(host, new ListEvents { Changeset = Guid.CreateVersion7() })));

        // Two combined.
        Assert.Equal(["entry.draftSaved"], Types(await ListAsync(host, new ListEvents { Type = "entry.*", Actor = Other, Client = "aronia-assistant" })));
        Assert.Empty(Types(await ListAsync(host, new ListEvents { Type = "entry.published", Client = "aronia-assistant" })));

        // A page at a time gives the same list.
        var paged = new List<string>();
        string? cursor = null;
        do
        {
            var page = await ListAsync(host, new ListEvents { Limit = 1, Cursor = cursor });
            paged.AddRange(Types(page));
            cursor = page.Next;
        }
        while (cursor is not null);
        Assert.Equal(Types(all), paged);

        // Bad input.
        var badCursor = await Assert.ThrowsAsync<ProblemException>(() => ListAsync(host, new ListEvents { Cursor = "x" }));
        Assert.Equal(("usage", "badCursor", "/cursor"), (badCursor.Problem.Code.WireName(), badCursor.Problem.Reason, Assert.Single(badCursor.Problem.Errors).Pointer));
        foreach (var limit in new[] { 0, 101 })
        {
            var badLimit = await Assert.ThrowsAsync<ProblemException>(() => ListAsync(host, new ListEvents { Limit = limit }));
            Assert.Equal(("usage", "badInput", "/limit"), (badLimit.Problem.Code.WireName(), badLimit.Problem.Reason, Assert.Single(badLimit.Problem.Errors).Pointer));
        }
        foreach (var type in new[] { "Entry", "entry.*.x", "entry." })
        {
            var badType = await Assert.ThrowsAsync<ProblemException>(() => ListAsync(host, new ListEvents { Type = type }));
            Assert.Equal(("usage", "badInput", "/type"), (badType.Problem.Code.WireName(), badType.Problem.Reason, Assert.Single(badType.Problem.Errors).Pointer));
        }
    }

    [Fact]
    public async Task Names_retention_and_nested_payloads_are_returned_as_stored()
    {
        await using var host = await StartAsync();
        var writer = ActorFor(host, Writer, "aronia-cli");
        var page = (await host.Executor.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Fields = new JsonObject { ["slug"] = "payload", ["heading"] = "Payload", ["publishedOn"] = "2027-03-01" },
        }, new ExecutionOptions(writer), Ct)).Entry.Id;
        await host.Executor.ExecuteAsync(new UpdateEntry
        {
            Entry = new EntryRef(page),
            Set = new JsonObject { ["heading"] = "Payload, edited" },
        }, new ExecutionOptions(writer), Ct);
        await host.Executor.ExecuteAsync(new CreateToken { Name = "Reader", Scopes = ["content:read"] }, new ExecutionOptions(host.Actor), Ct);

        var list = await ListAsync(host, new ListEvents { Limit = 100 });
        var created = Assert.Single(list.Items, e => e.Type == "entry.created");
        Assert.Equal(("Kari Nordmann", "aronia-cli"), (created.Actor.Name, created.Actor.Client));
        Assert.Equal(Aronia.Events.EventRetention.Audit, created.Retention);
        Assert.Equal((page, (Guid?)null), (created.Entry, created.Changeset));
        Assert.All(list.Items.Where(e => e.Type == "entry.draftSaved"), e => Assert.Equal(EventRetention.Draft, e.Retention));
        var token = Assert.Single(list.Items, e => e.Type == "token.created");
        Assert.Equal("Local developer", token.Actor.Name);
        Assert.Null(token.Entry);
        Assert.Null(token.Changeset);

        // Every payload is what the log stored, nested values included.
        foreach (var item in list.Items)
        {
            var stored = await Database.ScalarTextAsync(host, "SELECT payload::text FROM aronia.events WHERE id = $1", item.Id);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(stored!), item.Payload), $"{item.Type}: {item.Payload.ToJsonString()}");
        }
        Assert.Equal(["content:read"], token.Payload["scopes"]!.AsArray().Select(s => (string?)s));
    }

    [Fact]
    public async Task Only_audit_read_with_the_admin_scope_may_list_events_and_types_need_only_the_scope()
    {
        await using var host = await StartAsync();
        await SeedAsync(host);

        var editor = ActorFor(host, Writer);
        var refused = await Assert.ThrowsAsync<ProblemException>(() => ListAsync(host, new ListEvents(), editor));
        Assert.Equal(("refused", "missingPermission"), (refused.Problem.Code.WireName(), refused.Problem.Reason));
        var wrongScope = ActorFor(host, Auditor, "aronia-cli", "content:read");
        var noScope = await Assert.ThrowsAsync<ProblemException>(() => ListAsync(host, new ListEvents(), wrongScope));
        Assert.Equal(("refused", "missingScope"), (noScope.Problem.Code.WireName(), noScope.Problem.Reason));

        // audit.read with the admin scope reads events.
        var auditor = ActorFor(host, Auditor, "aronia-cli");
        Assert.NotEmpty((await ListAsync(host, new ListEvents(), auditor)).Items);

        // events.types needs only the admin scope: an audit reader without webhooks.manage gets the labels.
        var types = await host.Executor.ExecuteAsync(new Aronia.Events.ListEventTypes(), new ExecutionOptions(auditor), Ct);
        Assert.Contains(types.Items, t => t.Name == "entry.created");
    }

    [Fact]
    public async Task Draft_events_go_when_retention_prunes_them_and_audit_events_stay()
    {
        await using var host = await StartAsync();
        await SeedAsync(host);
        Assert.Contains((await ListAsync(host, new ListEvents { Type = "entry.draftSaved" })).Items, e => e.Retention == EventRetention.Draft);

        host.Clock.Advance(TimeSpan.FromDays(100));
        await host.ExecuteAsync(new RunJob { Job = "retention.prune" });
        await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct);

        Assert.Empty((await ListAsync(host, new ListEvents { Type = "entry.draftSaved" })).Items);
        Assert.NotEmpty((await ListAsync(host, new ListEvents { Type = "entry.*", Limit = 100 })).Items);
        Assert.Equal(["entry.published", "entry.created"], Types(await ListAsync(host, new ListEvents { Type = "entry.*", Limit = 100 })));
    }

    [Fact]
    public async Task The_changeset_and_client_filters_are_index_scans()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres' EXPLAIN; SQLite's plan is tested in HistoryVisibilityStepsTests.");
        await using var host = await StartAsync();
        await Database.ExecuteAsync(host, """
            INSERT INTO aronia.events (id, type, retention, entry_id, changeset_id, actor, payload, cache_tags, at)
            SELECT gen_random_uuid(), 'entry.draftSaved', 'draft', NULL,
                   ('00000000-0000-7000-8000-' || lpad(((n % 500) + 1)::text, 12, '0'))::uuid,
                   jsonb_build_object('kind', 'user', 'id', 'someone', 'client', 'client-' || (n % 1000)),
                   '{}', '{}', $1
            FROM generate_series(1, 30000) n
            """, host.Clock.GetUtcNow());
        await Database.ExecuteAsync(host, "ANALYZE aronia.events");
        await using var connection = new NpgsqlConnection(host.ConnectionString);
        await connection.OpenAsync(Ct);
        await using (var path = new NpgsqlCommand("SET search_path = aronia", connection))
        {
            await path.ExecuteNonQueryAsync(Ct);
        }

        async Task<string> PlanAsync(string sql, NpgsqlParameter[] parameters)
        {
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, TIMING OFF) " + sql, connection);
            explain.Parameters.AddRange(parameters);
            var lines = new List<string>();
            await using var reader = await explain.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                lines.Add(reader.GetString(0));
            }
            return string.Join("\n", lines);
        }

        var changeset = Guid.Parse("00000000-0000-7000-8000-000000000001");
        var (changesetSql, changesetParameters) = PostgresContentStore.ListEventsSql(new EventListFilter { Changeset = changeset }, null, 21);
        var changesetPlan = await PlanAsync(changesetSql, changesetParameters);
        output.WriteLine($"changeset filter plan:\n{changesetPlan}");
        Assert.Contains("events_changeset", changesetPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on events ev", changesetPlan, StringComparison.Ordinal);

        var (clientSql, clientParameters) = PostgresContentStore.ListEventsSql(new EventListFilter { Client = "client-7" }, null, 21);
        var clientPlan = await PlanAsync(clientSql, clientParameters);
        output.WriteLine($"client filter plan:\n{clientPlan}");
        Assert.Contains("events_client", clientPlan, StringComparison.Ordinal);
        Assert.DoesNotContain("Seq Scan on events ev", clientPlan, StringComparison.Ordinal);
    }
}
