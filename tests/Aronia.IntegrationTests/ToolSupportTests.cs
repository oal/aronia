using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.AspNetCore;
using Aronia.Identity;
using Aronia.Json;
using Aronia.Mcp;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Search;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>The operations the CLI, the stdio MCP and aronia doctor need (M5-B): entries.find, system.status, MCP tool metadata.</summary>
public sealed class ToolSupportTests
{
    [Fact]
    public async Task Entries_find_lists_drafts_by_type_site_and_title_a_page_at_a_time()
    {
        await using var host = await Hosts.StartAsync();
        var root = await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        var spring = await Entries.CreateAsync(host, Entries.LandingPage("spring", "Spring news", site: "main", parent: root));
        await Entries.CreateAsync(host, Entries.LandingPage("autumn", "Autumn_100% news", site: "main", parent: root));
        var author = await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var cs = await Cs.CreateAsync(host);
        var hidden = (string)(await host.Authoring.PostJson("entries", Entries.LandingPage("draft", "Spring plan", site: "main", parent: root).Also(b => b["changeset"] = cs)))
            .Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;

        List<string?> Ids(JsonNode list) => [.. list["items"]!.AsArray().Select(i => (string?)i!["id"])];
        var pages = (await host.Authoring.GetJson("entries?type=landingPage&site=main")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal(3, pages["items"]!.AsArray().Count);
        Assert.DoesNotContain(author, Ids(pages));
        Assert.Equal("Spring news", (string?)pages["items"]!.AsArray().Single(i => (string?)i!["id"] == spring)!["title"]);
        // Title text, case-insensitively, drafts included; LIKE wildcards are text.
        Assert.Equal([spring], Ids((await host.Authoring.GetJson("entries?q=SPRING")).Expect(HttpStatusCode.OK).Json));
        Assert.Single((await host.Authoring.GetJson($"entries?q={Uri.EscapeDataString("_100%")}")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        Assert.Empty((await host.Authoring.GetJson("entries?q=%25%25")).Expect(HttpStatusCode.OK).Json["items"]!.AsArray());
        // An entry created in a changeset is found only through it.
        Assert.Contains(hidden, Ids((await host.Authoring.GetJson($"entries?q=spring&changeset={cs}")).Expect(HttpStatusCode.OK).Json));
        // Pages: newest first, with a cursor until the last.
        var first = (await host.Authoring.GetJson("entries?limit=2")).Expect(HttpStatusCode.OK).Json;
        var second = (await host.Authoring.GetJson($"entries?limit=2&cursor={first["next"]}")).Expect(HttpStatusCode.OK).Json;
        Assert.Null((string?)second["next"]);
        Assert.Equal(4, Ids(first).Concat(Ids(second)).Distinct().Count());
        (await host.Authoring.GetJson("entries?cursor=nonsense")).Problem(HttpStatusCode.BadRequest, "usage", "badInput");
        (await host.Authoring.GetJson("entries?type=nope")).Problem(HttpStatusCode.BadRequest, "usage", "unknownType");
        // Deleted entries, to restore one.
        (await host.Authoring.PostJson($"entries/{author}/delete")).Expect(HttpStatusCode.OK);
        Assert.Equal([author], Ids((await host.Authoring.GetJson("entries?deleted=true")).Expect(HttpStatusCode.OK).Json));
    }

    [Fact]
    public async Task System_status_reports_the_roles_the_schema_and_each_consumers_lag()
    {
        await using var host = await Hosts.StartAsync();
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        var status = (await host.Authoring.GetJson("status")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("development", (string?)status["environment"]);
        Assert.False((bool)status["scheduler"]!["on"]!);
        Assert.True((bool)status["schema"]!["applied"]!);
        // The test host stamped its database: it is this environment's (M10-B).
        Assert.Equal("no", (string?)status["restored"]);
        // The publish's events wait for the indexer (they may be held back a moment by other tests' transactions).
        var consumer = status["consumers"]!.AsArray().Single(c => (string?)c!["name"] == SearchIndexer.Consumer);
        Assert.True((long)consumer!["pending"]! >= 0);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_modules_mcp_tool_is_in_its_operations_metadata()
    {
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default));
        var echo = (await host.Authoring.GetJson("operations/testModule.echo")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("echo_message", (string?)echo["mcpTool"]!["name"]);
        Assert.Equal("Echo a message back (a module tool, for tests).", (string?)echo["mcpTool"]!["description"]);
        // The core's curated tools are declared the same way, with a title and the annotations both MCP servers use.
        var getEntry = (await host.Authoring.GetJson("operations/entries.get")).Expect(HttpStatusCode.OK).Json["mcpTool"]!;
        Assert.Equal("get_entry", (string?)getEntry["name"]);
        Assert.Equal("Get an entry", (string?)getEntry["title"]);
        Assert.True((bool?)getEntry["annotations"]!["readOnlyHint"]);
        Assert.True((bool?)(await host.Authoring.GetJson("operations/changesets.publish")).Json["mcpTool"]!["annotations"]!["destructiveHint"]);
        Assert.Null((await host.Authoring.GetJson("operations/entries.publish")).Expect(HttpStatusCode.OK).Json["mcpTool"]);
    }

    [Fact]
    public async Task An_agent_confirms_what_acts_outside_before_it_runs_and_nobody_else_is_asked()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>()
            .AddOperations(TestModuleOperations.Descriptors, TestModuleOperations.AddHandlers, TestModuleJsonContext.Default),
            configuration: new Dictionary<string, string?>
            {
                ["Aronia:Access:Grants:announcer:User"] = "system:test.announcer", ["Aronia:Access:Grants:announcer:Roles:0"] = "editor",
            });
        var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken
        {
            Name = "Claude", Client = "Claude", Agent = true, Scopes = ["content:write"],
        })).Secret);
        var word = $"word-{Guid.NewGuid():n}";
        JsonObject Body() => new() { ["word"] = word };
        int Announced() => AnnounceHandler.Announced.Count(w => w == word);

        var refused = await agent.PostJson("test-module/announce", Body());
        refused.Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Contains("dryRun=true", (string?)refused.Json["hint"], StringComparison.Ordinal);
        Assert.Equal(0, Announced());

        // The dry run gives the token, which runs the call once.
        var asked = (await agent.PostJson("test-module/announce", Body(), r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        Assert.Equal(0, Announced());
        for (var i = 0; i < 2; i++)
        {
            (await agent.PostJson("test-module/announce", Body(), r => r.Headers.Add("Aronia-Confirm-Token", asked.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
            Assert.Equal(1, Announced());
        }

        // A person's client and the site's own code aren't asked.
        (await host.Authoring.PostJson("test-module/announce", Body())).Expect(HttpStatusCode.OK);
        Assert.Equal(2, Announced());
        var access = host.Services.GetRequiredService<AccessOptions>();
        await host.Services.GetRequiredService<OperationExecutor>().ExecuteAsync(new Announce { Word = word },
            new ExecutionOptions(Actor.ForCode("test.announcer", access)), ct);
        Assert.Equal(3, Announced());
    }

    [Fact]
    public async Task An_mcp_tool_error_keeps_a_publish_checks_error_title()
    {
        const string leak = "kari@example.org";
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddMcp();
            cms.Services.AddSingleton<CheckProbe>();
            cms.AddValidator<Author, LeakyAuthorCheck>();
        });
        var probe = host.Services.GetRequiredService<CheckProbe>();
        var author = (string)(await host.Authoring.PostJson("entries", new JsonObject
        {
            ["type"] = "author",
            ["locale"] = "en",
            ["target"] = "shared",
            ["fields"] = new JsonObject { ["name"] = "Kari", ["bio"] = "Writes about bikes.", ["email"] = leak },
        })).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await host.Authoring.PostJson($"entries/{author}/publish", new JsonObject())).Expect(HttpStatusCode.OK);
        var changeset = await Cs.CreateAsync(host, "MCP check");
        (await Cs.PatchAsync(host, author, changeset, new JsonObject { ["name"] = "Kari N" })).Expect(HttpStatusCode.OK);
        probe.Reject = true;
        var toolset = host.Services.GetRequiredService<McpToolset>();
        var arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            new JsonObject { ["changeset"] = changeset, ["dryRun"] = true }.ToJsonString())!;
        var result = await toolset.CallAsync(host.Actor, null!, "publish_changeset", arguments, TestContext.Current.CancellationToken);
        Assert.True(result.IsError);
        var text = Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(result.Content)).Text;
        var error = JsonNode.Parse(text)!["error"]!;
        Assert.Equal("checkFailed", (string?)error["reason"]);
        var item = Assert.Single(error["errors"]!.AsArray().OfType<JsonObject>());
        Assert.Equal($"Bad email {leak}", (string?)item["message"]);
        Assert.Equal($"Bad email {leak}", (string?)item["title"]!["en"]);
        Assert.Equal($"Dårlig e-post {leak}", (string?)item["title"]!["nb"]);
        Assert.Equal($"Detail: {leak}", (string?)item["detail"]);
        Assert.Equal($"Hint: {leak}", (string?)item["hint"]);
    }

    [Fact]
    public async Task What_an_agent_is_asked_about_is_what_its_tools_say()
    {
        await using var host = await Hosts.StartAsync();
        var operations = host.Services.GetRequiredService<OperationCatalog>().Operations;
        Assert.All(operations, o => Assert.Equal(ConfirmationRules.AsksFirst(o.Metadata), McpToolRules.Annotations(o.Metadata).DestructiveHint));
        Assert.All(operations, o => Assert.False(o.Metadata.Effect == Effect.Read && ConfirmationRules.AsksFirst(o.Metadata)));
        // What is refused before it runs. A new one is right to be here when what it does outside can't be rolled back.
        Assert.Equal(["webhooks.redeliver", "webhooks.test"], operations.Where(o => o.Metadata.Effect == Effect.External).Select(o => o.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task System_reset_clears_everything_derived_from_content_idempotency_keys_and_consumer_cursors()
    {
        await using var host = await Hosts.StartAsync();
        var kari = (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "seed-kari"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        var comment = (await host.Authoring.PostJson("comments", new JsonObject { ["entry"] = (string)kari!, ["body"] = "Who?" })).Expect(HttpStatusCode.Created).Json["id"];
        (await host.Authoring.PostJson($"comments/{comment}/replies", new JsonObject { ["body"] = "Kari." })).Expect(HttpStatusCode.OK);
        await host.Services.GetRequiredService<SearchIndexer>().RunAsync(TestContext.Current.CancellationToken);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.idempotency_keys") > 0);
        Assert.True(await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.consumers") > 0);

        var asked = (await host.Authoring.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson("system/reset", null, r =>
        {
            if (asked.Header("Aronia-Confirm-Token") is { } token)
            {
                r.Headers.Add("Aronia-Confirm-Token", token);
            }
        })).Expect(HttpStatusCode.OK);
        foreach (var table in new[] { "entries", "comments", "comment_replies", "idempotency_keys", "consumers", "search_documents" })
        {
            Assert.Equal(0, await Database.ScalarAsync(host, $"SELECT count(*) FROM aronia.{table}"));
        }
        // The event log starts over with the reset's own event.
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "content.reset"));
        // The same idempotency key creates the entry again instead of replaying a result that names a deleted entry.
        var again = (await host.Authoring.PostJson("entries", Entries.Author("Kari"), r => r.Headers.Add("Idempotency-Key", "seed-kari"))).Expect(HttpStatusCode.Created);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", Guid.Parse((string)again.Json["entry"]!["id"]!)));
    }

    [Fact]
    public async Task A_development_dry_run_counts_without_deleting_or_locking_and_an_agents_unconfirmed_reset_deletes_nothing()
    {
        // #28: development used to count by truncating and rolling back, which locked every content table meanwhile.
        var ct = TestContext.Current.CancellationToken;
        await using var host = await Hosts.StartAsync();
        await Entries.CreateAndPublishAsync(host, Entries.Author("Kari"));
        await Entries.CreateAsync(host, Entries.Author("Ola"));
        var agent = host.CreateAuthoringClient((await host.ExecuteAsync(new Aronia.Operations.Tokens.CreateToken
        {
            Name = "Claude", Client = "Claude", Agent = true, Scopes = ["admin"],
        })).Secret);

        // A reader holds versions, entries and events, tables a TRUNCATE (and the real call's table locks) would wait for:
        // neither the dry run nor an agent's unconfirmed call does.
        await using (var reader = await TestDb.OpenAsync(host))
        {
            await using var holding = await reader.BeginReadAsync();
            await reader.ScalarAsync("SELECT (SELECT count(*) FROM aronia.versions) + (SELECT count(*) FROM aronia.entries) + (SELECT count(*) FROM aronia.events)");
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bounded.CancelAfter(TimeSpan.FromSeconds(20));
            var dry = (await host.Authoring.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true")).WaitAsync(bounded.Token)).Expect(HttpStatusCode.OK);
            Assert.Equal(2, (long)dry.Json["entries"]!);
            (await agent.PostJson("system/reset", null).WaitAsync(bounded.Token)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
            var asked = (await agent.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true")).WaitAsync(bounded.Token)).Expect(HttpStatusCode.OK);
            Assert.Equal(2, (long)asked.Json["entries"]!);
            await holding.RollbackAsync(ct);

            // The agent confirms with its dry run's token; a person's call in development needs none.
            Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
            var reset = (await agent.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Confirm-Token", asked.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
            Assert.Equal(2, (long)reset.Json["entries"]!);
        }
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        await Entries.CreateAsync(host, Entries.Author("Nora"));
        Assert.Equal(1, (long)(await host.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK).Json["entries"]!);
    }

    [Fact]
    public async Task A_reset_drops_unsent_deliveries_clears_migration_records_and_starts_the_log_with_content_reset()
    {
        // #27: what names the deleted content outside it.
        var ct = TestContext.Current.CancellationToken;
        await using var receiver = await FakeReceiver.StartAsync();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddContentMigration<TrimAuthorNames>());
        (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "events", ["url"] = receiver.Url("events"), ["events"] = new JsonArray("*") })).Expect(HttpStatusCode.Created);
        (await host.Authoring.PostJson("webhooks", new JsonObject { ["name"] = "front-end", ["url"] = receiver.Url("revalidate"), ["kind"] = "revalidate" })).Expect(HttpStatusCode.Created);
        var kari = await Entries.CreateAndPublishAsync(host, Entries.Author("  Kari  "));
        await Entries.CreateAndPublishAsync(host, Entries.LandingPage("home", "Home", site: "main"));
        (await host.Authoring.PostJson("migrations/2027-03-trim-author-names/run", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.content_migrations"));
        var treeVersion = await Database.ScalarAsync(host, "SELECT coalesce(max(version), 0) FROM aronia.tree_versions WHERE site_id = 'main' AND locale = 'en'");

        // The deliveries are queued, not sent (the receiver is never called before the reset).
        var dispatcher = host.Services.GetRequiredService<Aronia.Webhooks.WebhookDispatcher>();
        await host.WaitForEventsAsync(ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE state = 'pending' AND payload::text LIKE '%' || $1 || '%'", kari) == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the publish's deliveries are queued");
            await dispatcher.RunAsync(ct);
            await Task.Delay(50, ct);
        }
        var queued = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE state = 'pending'");

        (await host.Authoring.PostJson("system/reset", null)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE state IN ('pending', 'sending')"));
        Assert.Equal(queued, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhook_deliveries WHERE state = 'dead' AND last_error LIKE 'content reset by %'"));
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.webhooks WHERE enabled"));
        // The migration's record went with its changeset: it runs again over the content that comes in next.
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.content_migrations"));
        // The log starts with the reset, which names every site (each locale's trees count it).
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE type = 'content.reset' AND (payload ->> 'entries')::int = 2 AND (payload ->> 'deliveriesDropped')::int = $1", (int)queued));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.events WHERE cache_tags @> ARRAY['s:main', 'x:main', 'r:main:en', 's:docs', 'x:docs', 'r:docs:nb']"));
        Assert.Equal(treeVersion + 1, await Database.ScalarAsync(host, "SELECT version FROM aronia.tree_versions WHERE site_id = 'main' AND locale = 'en'"));

        // What goes out from now: the reset itself (to the events webhook, and as a purge of every site to the front end),
        // nothing queued before it.
        var sender = host.Services.GetRequiredService<Aronia.Webhooks.WebhookSender>();
        await host.WaitForEventsAsync(ct);
        deadline = DateTime.UtcNow.AddSeconds(30);
        while (receiver.Requests.Count < 2)
        {
            Assert.True(DateTime.UtcNow < deadline, "the reset's deliveries arrive");
            await dispatcher.RunAsync(ct);
            await sender.RunAsync(ct);
            // A first attempt that failed under load waits for its retry, so the clock moves past the backoff between runs.
            host.Clock.Advance(TimeSpan.FromMinutes(1));
            await Task.Delay(50, ct);
        }
        Assert.All(receiver.Requests, r => Assert.DoesNotContain(kari, r.Body, StringComparison.Ordinal));
        Assert.Contains(receiver.Requests, r => r.Path.EndsWith("events", StringComparison.Ordinal) && r.Body.Contains("\"content.reset\"", StringComparison.Ordinal));
        Assert.Contains(receiver.Requests, r => r.Path.EndsWith("revalidate", StringComparison.Ordinal) && r.Body.Contains("\"s:main\"", StringComparison.Ordinal));

        // The same author again, as a seed would bring it: the migration isn't recorded as applied, so it runs over it.
        await Entries.CreateAndPublishAsync(host, Entries.Author("  Kari  "));
        var again = (await host.Authoring.PostJson("migrations/2027-03-trim-author-names/run", new JsonObject { ["publish"] = true })).Expect(HttpStatusCode.OK).Json;
        Assert.NotEqual(true, (bool?)again["alreadyApplied"]);
        Assert.Single(again["steps"]!.AsArray());
    }

    /// <summary>A deployed host of the given environment kind, with built-in users and an administrator granted in configuration.</summary>
    private static Task<AroniaTestHost> StartDeployedAsync(string environment) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms => cms.AddSite<MainSite>().AddSite<DocsSite>().AddIdentity(), configuration: new Dictionary<string, string?>
        {
            ["Aronia:Environment"] = environment,
            ["Aronia:Authoring:DevelopmentToken"] = null,
            ["Aronia:Identity:Issuer"] = "https://cms.example.com",
            ["Aronia:Access:Grants:ops@example.com:Roles:0"] = "admin",
        });

    [Fact]
    public async Task A_test_environment_resets_with_a_confirm_token_and_keeps_its_users_and_tokens()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartDeployedAsync("test");
        using var admin = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("ops@example.com", "Ops", ["admin"], ct));
        var kari = (string)(await admin.PostJson("entries", Entries.Author("Kari"))).Expect(HttpStatusCode.Created).Json["entry"]!["id"]!;
        (await admin.PostJson("entries", Entries.Author("Ola"))).Expect(HttpStatusCode.Created);

        // A person's own call needs the token too here: the dry run counts what goes, and the real call confirms it.
        (await admin.PostJson("system/reset", null)).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        var dry = (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        Assert.Equal(2, (long)dry.Json["entries"]!);
        Assert.Equal(2, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        var token = dry.Header("Aronia-Confirm-Token");
        Assert.NotNull(token);

        // Content changed after the dry run, though no more entries than it counted: its token no longer confirms the call.
        (await admin.PatchJson($"entries/{kari}", new JsonObject { ["set"] = new JsonObject { ["name"] = "Kari Nordmann" } })).Expect(HttpStatusCode.OK);
        (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Confirm-Token", token))).Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        (await admin.PostJson("entries", Entries.Author("Nora"))).Expect(HttpStatusCode.Created);
        Assert.Equal(3, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));

        // An invited person, who signs in with a passkey: people and their credentials outlive the content.
        JsonObject Invite() => new() { ["email"] = "tester@example.com", ["roles"] = new JsonArray("editor"), ["delivery"] = "link" };
        var asked = (await admin.PostJson("users", Invite(), r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.Created);
        (await admin.PostJson("users", Invite(), r => r.Headers.Add("Aronia-Confirm-Token", asked.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.Created);
        var users = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.users");
        var tokens = await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens");
        Assert.True(users > 0 && tokens > 0);

        var again = (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Expect(HttpStatusCode.OK);
        var reset = (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Confirm-Token", again.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
        Assert.Equal(3, (long)reset.Json["entries"]!);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        // The user and the token stay, and the seed can go in again.
        Assert.Equal(users, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.users"));
        Assert.Equal(tokens, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.api_tokens"));
        (await admin.PostJson("entries", Entries.Author("Kari"))).Expect(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_test_host_refuses_to_reset_a_database_another_environment_stamped()
    {
        var ct = TestContext.Current.CancellationToken;
        var host = await StartDeployedAsync("test");
        try
        {
            // The connection string points at production's database (or a copy not yet adopted).
            await Database.ExecuteAsync(host, "UPDATE aronia.environment SET environment_id = $1, name = 'prod', kind = 'production'", Guid.CreateVersion7());
            host = await host.RestartAsync();
            using var admin = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("ops@example.com", "Ops", ["admin"], ct));
            (await admin.PostJson("entries", Entries.Author("Kari"))).Expect(HttpStatusCode.Created);
            (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Problem(HttpStatusCode.Forbidden, "refused", "environmentPolicy");
            Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("staging")]
    [InlineData("production")]
    public async Task Staging_and_production_refuse_a_reset(string environment)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await StartDeployedAsync(environment);
        using var admin = host.CreateAuthoringClient(await host.Services.IssueUserTokenAsync("ops@example.com", "Ops", ["admin"], ct));
        (await admin.PostJson("entries", Entries.Author("Kari"))).Expect(HttpStatusCode.Created);
        (await admin.PostJson("system/reset", null, r => r.Headers.Add("Aronia-Dry-Run", "true"))).Problem(HttpStatusCode.Forbidden, "refused", "environmentPolicy");
        (await admin.PostJson("system/reset", null)).Problem(HttpStatusCode.Forbidden, "refused", "environmentPolicy");
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries"));
    }
}
