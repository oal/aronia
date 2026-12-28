using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Aronia.Content;
using Aronia.EntityFrameworkCore;
using Aronia.Events;
using Aronia.Hosting;
using Aronia.Jobs;
using Aronia.Operations.Changesets;
using Aronia.Plans;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Search;
using Aronia.Testing;
using Aronia.TestStorage;
using Aronia.Webhooks;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>
/// Hosts that run while another one applies a newer model (docs/spec/04-schema.md#applying-plans): two hosts on one database,
/// the second with the test model edited as its own.
/// </summary>
public sealed class RunningHostTests
{
    internal const string Skip = "A second host is a second process on the database, which SQLite storage refuses.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The test model, or the version of it a test starts its next host with.</summary>
    internal sealed class Versioned : IContentModel
    {
        private static readonly AsyncLocal<ContentModel?> Next = new();

        public static ContentModel Model => Next.Value ?? TestModel.TestModel.Model;

        public static Task<AroniaTestHost> StartAsync(AroniaTestHost host, string hash, Action<JsonObject> edit, IReadOnlyDictionary<string, string?>? configuration = null)
        {
            var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
            edit(manifest);
            return StartManifestAsync(host, hash, manifest, configuration);
        }

        /// <summary>Starts a replica on the test model edited from a manifest a test composed itself.</summary>
        internal static async Task<AroniaTestHost> StartManifestAsync(AroniaTestHost host, string hash, JsonObject manifest, IReadOnlyDictionary<string, string?>? configuration = null)
        {
            manifest["hash"] = hash;
            var model = TestModel.TestModel.Model;
            Next.Value = new ContentModel(manifest.ToJsonString(), hash, model.Types, model.Sites);
            try
            {
                return await host.StartReplicaAsync(configuration ?? new Dictionary<string, string?>());
            }
            finally
            {
                Next.Value = null;
            }
        }
    }

    private static Task<AroniaTestHost> StartAsync() =>
        AroniaTestHost.StartAsync<Versioned>(cms => cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>().AddEventHandler<Watcher>());

    private sealed class Watcher : IEventHandler
    {
        public static EventHandlerDefinition Definition { get; } = new("watcher", ["entry.published"]);

        public Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    internal static JsonArray Fields(JsonObject manifest, string type) => SchemaPlanTests.Type(manifest, type)["fields"]!.AsArray();

    internal static JsonObject Field(JsonObject manifest, string type, string key) => (JsonObject)Fields(manifest, type).Single(f => (string?)f!["key"] == key)!;

    internal static void Rename(JsonObject manifest, string type, string from, string to)
    {
        var field = Field(manifest, type, from);
        field["key"] = to;
        field["renamedFrom"] = new JsonArray(from);
    }

    private static void Remove(JsonObject manifest, string type, string key) => Fields(manifest, type).Remove(Field(manifest, type, key));

    private static void AddStrapline(JsonObject manifest)
    {
        var added = (JsonObject)Field(manifest, "landingPage", "tagline").DeepClone();
        added["key"] = "strapline";
        Fields(manifest, "landingPage").Add((JsonNode)added);
    }

    private static void Admit(JsonObject manifest, string type, string key, string name) => Field(manifest, type, key)["visibility"] = new JsonArray(name);

    internal static Task FollowAsync(AroniaTestHost host) => host.Services.GetRequiredService<SchemaFollower>().FollowAsync(Ct);

    internal static async Task<HttpStatusCode> HealthAsync(AroniaTestHost host, string check)
    {
        using var client = new HttpClient(host.CreateHandler()) { BaseAddress = new Uri("http://localhost") };
        return (await client.GetAsync(new Uri($"/health/{check}", UriKind.Relative), Ct)).StatusCode;
    }

    private static Task<Reply> SetAsync(AroniaTestHost host, string entry, string field, string value) =>
        host.Authoring.PatchJson($"entries/{entry}", new JsonObject { ["set"] = new JsonObject { [field] = value } });

    private static async Task<JsonObject> FieldsAsync(AroniaTestHost host) =>
        (await Routes.ResolveAsync(host, "/")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!.AsObject();

    private static Task<string> HomeAsync(AroniaTestHost host) =>
        Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", site: "main", extra: new JsonObject { ["summary"] = "Short", ["tagline"] = "Tag" }));

    [Fact]
    public async Task Every_host_checks_which_model_is_applied_while_it_runs()
    {
        await using var host = await StartAsync();
        var check = host.Services.GetServices<IHostedService>().OfType<BackgroundService>().Single(s => s.GetType().Name == "SchemaFollowService");
        // SQLite storage has one process, and so nobody else who applies a model: its follow service ends at once, which can
        // take a moment under load. Postgres storage has one follow service running so another host can apply a model.
        if (SqliteTestStorage.Selected)
        {
            await check.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.True(check.ExecuteTask.IsCompleted);
        }
        else
        {
            Assert.False(check.ExecuteTask!.IsCompleted);
        }
    }

    [Fact]
    public async Task A_running_host_goes_on_beside_compatible_changes_and_reads_by_the_applied_model()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await HomeAsync(host);
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m =>
        {
            Rename(m, "landingPage", "summary", "lead");
            AddStrapline(m);
        });
        await FollowAsync(host);

        var fields = await FieldsAsync(host);
        Assert.Equal(("Short", "Tag"), ((string?)fields["summary"], (string?)fields["tagline"]));
        Assert.False(fields.ContainsKey("lead") || fields.ContainsKey("strapline"));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await HealthAsync(host, "ready"), await HealthAsync(host, "live")));

        // It writes what both know, and what it can't write stays the other's.
        (await SetAsync(host, page, "summary", "Stale")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        (await SetAsync(host, page, "heading", "Here")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var there = await FieldsAsync(newer);
        Assert.Equal(("Here", "Short"), ((string?)there["heading"], (string?)there["lead"]));
    }

    [Fact]
    public async Task An_older_host_writes_the_sort_keys_of_a_field_only_the_applied_model_sorts_by()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("home", site: "main", extra: new JsonObject { ["tagline"] = "Ålesund" }));
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m => Field(m, "landingPage", "tagline")["sortable"] = true);
        await FollowAsync(host);

        // The older host doesn't know the applied model sorts by 'tagline', and its publish and draft write still carry the key.
        (await SetAsync(host, page, "tagline", "Bergen")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        (await SetAsync(host, page, "tagline", "Ørsta")).Expect(HttpStatusCode.OK);
        async Task<JsonObject> KeysAsync(string table) => JsonNode.Parse((await Database.ScalarTextAsync(host, TestDb.Either(
            $"SELECT sort_keys::text FROM aronia.{table} WHERE entry_id = $1::uuid AND locale = 'en'",
            $"SELECT sort_keys FROM {table} WHERE entry_id = $1 AND locale = 'en'"), page))!)!.AsObject();
        Assert.Equal(SortKeys.Of("Bergen", "en"), (string?)(await KeysAsync("published_documents"))["tagline"]);
        Assert.Equal(SortKeys.Of("Ørsta", "en"), (string?)(await KeysAsync("draft_documents"))["tagline"]);
    }

    [Fact]
    public async Task An_older_host_indexes_content_by_the_applied_model()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await Entries.CreateAndPublishAsync(host,
            Entries.LandingPage("home", site: "main", extra: new JsonObject { ["body"] = new JsonObject { ["$markdown"] = "Marmalade" } }));
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m => Rename(m, "landingPage", "body", "story"));

        // It hasn't looked yet: the event that says a plan was applied is what tells it.
        Assert.False(host.Services.GetRequiredService<SchemaRegistry>().IsOlder);
        await host.WaitForEventsAsync(Ct);
        var found = new JsonArray();
        for (var i = 0; i < 200 && found.Count == 0; i++)
        {
            if (await host.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct) == 0)
            {
                await Task.Delay(25, Ct);
            }
            found = host.Services.GetRequiredService<SchemaRegistry>().IsOlder
                ? (await newer.Query.GetJson("search?site=main&q=marmalade")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray() : found;
        }
        Assert.Equal(page, (string?)Assert.Single(found)!["id"]);
    }

    [Theory]
    [InlineData(SearchIndexer.Consumer)]
    [InlineData(WebhookDispatcher.Consumer)]
    public async Task A_host_looks_for_the_applied_model_before_it_takes_events(string consumer)
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        Task<int> RunAsync(AroniaTestHost on) => consumer == SearchIndexer.Consumer
            ? on.Services.GetRequiredService<SearchIndexer>().RunAsync(Ct) : on.Services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct);
        var page = await HomeAsync(host);
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", m => Remove(m, "landingPage", "tagline"));
        (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        // The other host takes every event so far, the plan's among them (handling events waits until they can be read).
        await newer.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.True(await RunAsync(newer) > 0);

        (await SetAsync(newer, page, "heading", "Then")).Expect(HttpStatusCode.OK);
        (await newer.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        await newer.RunEventHandlersAsync(cancellationToken: Ct);
        Assert.Equal(0, await RunAsync(host));
        Assert.True(host.Services.GetRequiredService<SchemaRegistry>().IsOutdated);
        Assert.True(await RunAsync(newer) > 0, "The events are left for the other host.");
    }

    [Fact]
    public async Task A_host_whose_plan_waits_goes_on_once_another_has_applied_it()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await HomeAsync(host);
        static void Edit(JsonObject m) => Remove(m, "landingPage", "tagline");
        await using var one = await Versioned.StartAsync(host, "sha256:newer", Edit);
        await using var two = await Versioned.StartAsync(host, "sha256:newer", Edit);
        (await SetAsync(two, page, "heading", "Early")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaPending");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, await HealthAsync(two, "ready"));

        (await one.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        await FollowAsync(two);
        (await SetAsync(two, page, "heading", "Then")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await HealthAsync(two, "ready"));
    }

    [Fact]
    public async Task A_running_host_beside_incompatible_changes_reads_writes_nothing_and_leaves_the_work_to_the_newer_one()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await HomeAsync(host);
        var changeset = (string)(await host.Authoring.PostJson("changesets", new JsonObject { ["title"] = "Later" })).Expect(HttpStatusCode.Created).Json["id"]!;
        (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["changeset"] = changeset, ["set"] = new JsonObject { ["heading"] = "Later" } })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{changeset}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") })).Expect(HttpStatusCode.OK);

        static void Edit(JsonObject m)
        {
            Admit(m, "landingPage", "summary", "signedIn");
            Remove(m, "landingPage", "tagline");
        }
        await using var newer = await Versioned.StartAsync(host, "sha256:newer", Edit);
        (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        await FollowAsync(host);
        // Its jobs' schedules begin here.
        await newer.Services.GetRequiredService<JobScheduler>().QueueDueAsync(Ct);

        // Reads go on, by the stricter of the two models; the check takes the host out of a load balancer.
        var fields = await FieldsAsync(host);
        Assert.Equal("Hello", (string?)fields["heading"]);
        Assert.False(fields.ContainsKey("summary"));
        (await host.Authoring.GetJson($"entries/{page}")).Expect(HttpStatusCode.OK);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK), (await HealthAsync(host, "ready"), await HealthAsync(host, "live")));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (await HealthAsync(newer, "ready"), await HealthAsync(newer, "live")));

        // No write, of any kind.
        var refused = await SetAsync(host, page, "heading", "Here");
        refused.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        Assert.NotNull(refused.Header("Retry-After"));
        (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
        (await host.Authoring.PostJson("jobs/retention/run", new JsonObject())).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");

        // And no background work: the host on the applied model does it.
        host.Clock.Advance(TimeSpan.FromDays(2));
        Assert.All(await WorkAsync(host), n => Assert.Equal(0, n));
        Assert.Equal("Hello", (string?)(await FieldsAsync(host))["heading"]);
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.True(await newer.RunEventHandlersAsync(cancellationToken: Ct) > 0, "The other host handles the events.");
        var done = await WorkAsync(newer);
        Assert.Equal(1, done[0]);
        Assert.True(done[2] > 0 && done[4] > 0, "The other host runs the jobs that came due, and indexes.");
        Assert.Equal("Later", (string?)(await FieldsAsync(host))["heading"]);
    }

    /// <summary>What each of a worker's loops did: the changesets published, runs, jobs, events handled and indexed, webhooks dispatched and sent.</summary>
    private static async Task<int[]> WorkAsync(AroniaTestHost host)
    {
        var services = host.Services;
        return
        [
            await services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct), await services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct),
            await services.GetRequiredService<JobScheduler>().RunDueAsync(Ct), await services.GetRequiredService<EventHandlers>().RunAsync(Ct),
            await services.GetRequiredService<SearchIndexer>().RunAsync(Ct), await services.GetRequiredService<WebhookDispatcher>().RunAsync(Ct),
            await services.GetRequiredService<WebhookSender>().RunAsync(Ct),
        ];
    }

    [Fact]
    public async Task A_host_works_again_when_the_next_model_is_compatible_with_its_own()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await HomeAsync(host);
        await using (var newer = await Versioned.StartAsync(host, "sha256:newer", m => Remove(m, "landingPage", "tagline")))
        {
            (await newer.Authoring.PostJson("schema/apply", new JsonObject { ["allowDestructive"] = true })).Expect(HttpStatusCode.OK);
        }
        await FollowAsync(host);
        (await SetAsync(host, page, "heading", "Here")).Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");

        // The field comes back, with another beside it.
        await using var next = await Versioned.StartAsync(host, "sha256:next", AddStrapline);
        await FollowAsync(host);
        (await SetAsync(host, page, "heading", "Here")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await HealthAsync(host, "ready"));
    }

    [Fact]
    public async Task A_host_that_cannot_read_the_applied_model_answers_503_until_it_can()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, Skip);
        await using var host = await StartAsync();
        var page = await HomeAsync(host);
        await AppliedAsync(host, 2, m => Field(m, "landingPage", "tagline")["kind"] = "hologram");
        await FollowAsync(host);

        foreach (var reply in new[]
        {
            await Routes.ResolveAsync(host, "/"), await host.Query.GetJson("entries?site=main&type=landingPage"), await host.Authoring.GetJson($"entries/{page}"),
            await host.Authoring.GetJson("entries/search?q=home"), await SetAsync(host, page, "heading", "Here"),
        })
        {
            reply.Problem(HttpStatusCode.ServiceUnavailable, "unavailable", "schemaAhead");
            Assert.NotNull(reply.Header("Retry-After"));
        }
        // The EF Core bridge's reads are refused where the query is made.
        await using var db = new EntityFramework.ReadOnlyDb(EntityFrameworkTestOptions.For<EntityFramework.ReadOnlyDb>(host));
        Assert.Equal("schemaAhead", Assert.Throws<ProblemException>(() => db.Published<TestModel.LandingPage>("main", "en")).Problem.Reason);
        Assert.All(await WorkAsync(host), n => Assert.Equal(0, n));
        Assert.Equal((HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK), (await HealthAsync(host, "ready"), await HealthAsync(host, "live")));
        (await host.Authoring.GetJson("schema")).Expect(HttpStatusCode.OK);

        await AppliedAsync(host, 3, AddStrapline);
        await FollowAsync(host);
        Assert.Equal("Short", (string?)(await FieldsAsync(host))["summary"]);
        Assert.Equal(Guid.Parse(page), (await db.Published<TestModel.LandingPage>("main", "en").SingleAsync(Ct)).Id.Id);
        (await SetAsync(host, page, "heading", "Here")).Expect(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.OK, await HealthAsync(host, "ready"));
    }

    /// <summary>Records the test model's manifest, edited, as the one another host applied.</summary>
    private static async Task AppliedAsync(AroniaTestHost host, int number, Action<JsonObject> edit)
    {
        var manifest = JsonNode.Parse(TestModel.TestModel.ManifestJson)!.AsObject();
        edit(manifest);
        manifest["hash"] = $"sha256:applied{number}";
        await Database.ExecuteAsync(host,
            "INSERT INTO aronia.schema_revisions (id, number, hash, manifest, plan, applied_at, applied_by) SELECT gen_random_uuid(), $1, $2, $3::jsonb, '{}', now(), applied_by FROM aronia.schema_revisions WHERE number = 1",
            number, $"sha256:applied{number}", manifest.ToJsonString());
    }
}
