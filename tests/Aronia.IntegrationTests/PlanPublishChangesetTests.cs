using Aronia.Postgres;
using System.Net;
using System.Text.Json.Nodes;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Plans;
using Aronia.Storage;
using Aronia.TestModel;
using Aronia.TestStorage;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aronia.IntegrationTests;

/// <summary>
/// Applying a publishing plan into a changeset that already holds entries (issue 564): every entry publishing will lock
/// is locked with the plan's own before the first write (ADR 0022), including entries the changeset holds, their stored
/// subtrees, drafted pages below them and drafted entries under a moved anchor.
/// </summary>
public sealed class PlanPublishChangesetTests
{
    private static readonly Guid Namespace = new("3d9f1a6b-4c2e-4f7a-9b8d-1e5a7c3f9d21");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Dictionary<string, string?>? extra = null, RetryLogs? logs = null, int? commandTimeout = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            if (commandTimeout is { } seconds && !SqliteTestStorage.Selected)
            {
                var postgres = (PostgresStorageOptions)cms.Services.Single(d => d.ServiceType == typeof(PostgresStorageOptions)).ImplementationInstance!;
                postgres.ConnectionString = new Npgsql.NpgsqlConnectionStringBuilder(postgres.ConnectionString) { CommandTimeout = seconds }.ConnectionString;
            }
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            if (logs is not null)
            {
                cms.Services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Information));
                cms.Services.AddSingleton<ILoggerProvider>(logs);
            }
        }, configuration: extra);

    private sealed class RetryLogs : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Enqueue(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }

    private static JsonObject Plan(string steps, Guid? changeset, bool publish, Guid? ns = null) => new()
    {
        ["version"] = 1,
        ["namespace"] = (ns ?? Namespace).ToString(),
        ["changeset"] = changeset is { } id
            ? new JsonObject { ["title"] = "Open", ["id"] = id.ToString() }
            : new JsonObject { ["title"] = "Plan" },
        ["steps"] = JsonNode.Parse($"[{steps}]"),
        ["publish"] = publish,
    };

    private static JsonObject Author(string key, string name) =>
        new() { ["create"] = "author", ["key"] = key, ["fields"] = new JsonObject { ["name"] = name } };

    private static async Task<JsonNode> ApplyAsync(AroniaTestHost host, JsonObject plan, bool dryRun = false) =>
        (await host.Authoring.PostJson(dryRun ? "plans/apply?dryRun=true" : "plans/apply", new JsonObject { ["plan"] = plan.DeepClone() }))
            .Expect(HttpStatusCode.OK).Json;

    private static Task<long> PublishedVersionsAsync(AroniaTestHost host, Guid entry) =>
        Database.ScalarAsync(host, "SELECT count(*) FROM aronia.versions WHERE entry_id = $1::uuid AND kind = 'published'", entry);

    private static Task<string?> DraftPathAsync(AroniaTestHost host, Guid entry, Guid layer) =>
        Database.ScalarTextAsync(host, "SELECT path FROM aronia.draft_routes WHERE entry_id = $1::uuid AND layer_id = $2::uuid AND kind = 'canonical' AND derived_from IS NULL", entry, layer);

    private static HttpClient Agent(AroniaTestHost host)
    {
        var client = host.CreateAuthoringClient();
        client.DefaultRequestHeaders.Add("Aronia-Agent", "true");
        client.DefaultRequestHeaders.Add("Aronia-Client", "claude");
        return client;
    }

    private static JsonObject ManyAuthorsPlan(Guid changeset, bool publish, int count = 21)
    {
        var steps = string.Join(",", Enumerable.Range(0, count).Select(i => Author($"s{i}", $"Author {i}").ToJsonString()));
        return Plan(steps, changeset, publish);
    }

    private static async Task<bool> WaitUntilWaitsForDraftRoutesAsync(AroniaTestHost host, Task<Reply> applying)
    {
        if (SqliteTestStorage.Selected)
        {
            // One writer: the plan waits for the writer's transaction before it starts.
            await Task.Delay(300, Ct);
            return !applying.IsCompleted;
        }
        for (var i = 0; i < 160; i++)
        {
            if (applying.IsCompleted)
            {
                return false;
            }
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return true;
            }
            await Task.Delay(25, Ct);
        }
        return false;
    }

    private static async Task WaitForLockWaitAsync(AroniaTestHost host)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return;
            }
            await Task.Delay(25, Ct);
        }
        throw new TimeoutException("No session started waiting for a lock.");
    }

    [Fact]
    public async Task Applying_a_publishing_plan_into_a_changeset_that_holds_another_entry_publishes_both()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var unnamed = DeterministicId.Create(Namespace, "unnamed");
        var named = DeterministicId.Create(Namespace, "named");
        await ApplyAsync(host, Plan(Author("unnamed", "Unnamed").ToJsonString(), changeset, publish: false));
        Assert.Equal(0, await PublishedVersionsAsync(host, unnamed));

        var plan = Plan(Author("named", "Named").ToJsonString(), changeset, publish: true);
        var dry = await ApplyAsync(host, plan, dryRun: true);
        Assert.True((bool)dry["dryRun"]!);
        Assert.Equal(changeset.ToString(), (string?)dry["changeset"]);
        Assert.Equal(0, await PublishedVersionsAsync(host, named));

        var real = await ApplyAsync(host, plan);
        Assert.True((bool)real["published"]!);
        Assert.Equal(changeset.ToString(), (string?)real["changeset"]);
        // The dry run saw what the real call did: the same steps, entries and warnings.
        Assert.Equal(dry["published"]!.ToJsonString(), real["published"]!.ToJsonString());
        Assert.Equal(dry["steps"]!.ToJsonString(), real["steps"]!.ToJsonString());
        Assert.Equal(dry["warnings"]!.ToJsonString(), real["warnings"]!.ToJsonString());

        Assert.True(await PublishedVersionsAsync(host, unnamed) > 0, "the author the changeset already held was not published");
        Assert.True(await PublishedVersionsAsync(host, named) > 0, "the plan's author was not published");
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)view["state"]);
    }

    [Fact]
    public async Task A_publishing_plan_into_a_changeset_that_holds_another_entry_keeps_the_plans_own_refusals_typed()
    {
        await using var host = await StartAsync();
        var changeset = Guid.NewGuid();
        var unnamed = DeterministicId.Create(Namespace, "unnamed");
        await ApplyAsync(host, Plan(Author("unnamed", "Unnamed").ToJsonString(), changeset, publish: false));

        var broken = new JsonObject { ["set"] = new JsonObject { ["$key"] = "missing" }, ["fields"] = new JsonObject { ["name"] = "Nobody" } };
        var plan = Plan(string.Join(",", Author("named", "Named").ToJsonString(), broken.ToJsonString()), changeset, publish: true);
        var problem = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan })).Problem(HttpStatusCode.NotFound, "not_found", "entry");
        Assert.StartsWith("Step 1 (set 'missing')", (string?)problem["detail"], StringComparison.Ordinal);
        Assert.Equal(0, await PublishedVersionsAsync(host, unnamed));
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("open", (string?)view["state"]);
        Assert.Single(view["entries"]!.AsArray(), e => (string?)e!["id"] == unnamed.ToString());
    }

    [Fact]
    public async Task A_plan_run_in_chunks_publishes_the_entries_its_changeset_already_holds()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Plans:DryRunStepLimit"] = "2",
            ["Aronia:Plans:ChunkSize"] = "1",
        });
        var changeset = Guid.NewGuid();
        var old = DeterministicId.Create(Namespace, "old");
        await ApplyAsync(host, Plan(Author("old", "Old").ToJsonString(), changeset, publish: false));

        var steps = string.Join(",", new[] { ("a", "A"), ("b", "B"), ("c", "C") }.Select(s => Author(s.Item1, s.Item2).ToJsonString()));
        var started = (await host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = Plan(steps, changeset, publish: true) }))
            .Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{started["run"]!["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.True((bool)run["result"]!["published"]!);
        Assert.Equal(changeset.ToString(), (string?)run["result"]!["changeset"]);

        foreach (var key in new[] { "old", "a", "b", "c" })
        {
            Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, key)) > 0, $"the author '{key}' was not published");
        }
    }

    [Fact]
    public async Task Publishing_a_changesets_move_of_a_page_with_children_and_another_changesets_draft_below_it()
    {
        await using var host = await StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var a = Guid.Parse(await Routes.PageAsync(host, "a", root.ToString()));
        var child = Guid.Parse(await Routes.PageAsync(host, "child", a.ToString()));
        var b = Guid.Parse(await Routes.PageAsync(host, "b", root.ToString()));

        // Another changeset has a page drafted under a, which the move re-projects.
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var drafted = Guid.Parse(await Entries.CreateAsync(host, Entries.LandingPage("drafted", "Drafted", site: "main", parent: a.ToString()).With("changeset", draftChangeset)));

        var moveChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Move" })).Id;
        (await Routes.MoveAsync(host, a.ToString(), new JsonObject { ["parent"] = b, ["changeset"] = moveChangeset })).Expect(HttpStatusCode.OK);

        var planChangeset = await ApplyAsync(host, Plan(Author("named", "Named").ToJsonString(), moveChangeset, publish: true));
        Assert.True((bool)planChangeset["published"]!);
        Assert.Equal(a.ToString(), await Routes.EntryAtAsync(host, "/b/a"));
        Assert.Equal(child.ToString(), await Routes.EntryAtAsync(host, "/b/a/child"));
        Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, "named")) > 0, "the plan's author was not published");

        var stillDrafted = (await host.Authoring.GetJson($"changesets/{draftChangeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(stillDrafted["entries"]!.AsArray(), e => (string?)e!["id"] == drafted.ToString());
    }

    [Fact]
    public async Task Applying_a_publishing_plan_into_a_changeset_whose_anchor_it_moves_locks_drafted_anchored_entries()
    {
        await using var host = await StartAsync();
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category",
            ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        var product = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = category },
        });
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var draftProduct = await Entries.CreateAsync(host, new JsonObject
        {
            ["type"] = "product",
            ["site"] = "main",
            ["changeset"] = draftChangeset.ToString(),
            ["fields"] = new JsonObject { ["slug"] = "draft", ["name"] = "Draft", ["category"] = category },
        });

        var anchorChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Rename category" })).Id;
        (await Routes.SlugAsync(host, category, "cycles", anchorChangeset.ToString())).Expect(HttpStatusCode.OK);
        var applied = await ApplyAsync(host, Plan(Author("named", "Named").ToJsonString(), anchorChangeset, publish: true));
        Assert.True((bool)applied["published"]!);
        Assert.Equal(product, await Routes.EntryAtAsync(host, "/products/cycles/roadster"));
        Assert.True(await PublishedVersionsAsync(host, DeterministicId.Create(Namespace, "named")) > 0, "the plan's author was not published");

        // The draft product in the other changeset is still there.
        var view = (await host.Authoring.GetJson($"changesets/{draftChangeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Contains(view["entries"]!.AsArray(), e => (string?)e!["id"] == draftProduct);
    }

    [Fact]
    public async Task A_writer_adding_an_entry_to_the_changeset_while_a_publishing_plan_runs_publishes_both_with_no_deadlock()
    {
        await using var host = await StartAsync();
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Open" })).Id;
        var writerEntry = DeterministicId.Create(Namespace, "writer");
        var planEntry = DeterministicId.Create(Namespace, "plan");

        // A writer transaction adds its entry to the changeset and keeps its locks until released.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var createInput = new CreateEntry
        {
            Type = "author",
            Id = writerEntry,
            Fields = new JsonObject { ["name"] = "Concurrent" },
            Changeset = changeset,
        };
        var writer = executor.RunInTransactionAsync(catalog.Get(typeof(CreateEntry)), host.Actor, createInput, async (ctx, token) =>
        {
            await ctx.StepAsync(new CreateEntryHandler(), createInput, token);
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }, Ct);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var applying = host.Authoring.PostJson("plans/apply", new JsonObject
        {
            ["plan"] = Plan(Author("plan", "Plan").ToJsonString(), changeset, publish: true),
        });
        if (SqliteTestStorage.Selected)
        {
            // SQLite has one writer: the plan waits for the writer's transaction to finish.
            await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        }
        else
        {
            await WaitForLockWaitAsync(host);
        }
        Assert.False(applying.IsCompleted, "the plan didn't wait for the writer's transaction");
        release.TrySetResult();
        await writer.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var applied = (await applying.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);

        Assert.True(await PublishedVersionsAsync(host, writerEntry) > 0, "the concurrent writer's entry was not published");
        Assert.True(await PublishedVersionsAsync(host, planEntry) > 0, "the plan's entry was not published");
        var view = (await host.Authoring.GetJson($"changesets/{changeset}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)view["state"]);
    }

    [Fact]
    public async Task A_publishing_plans_confirm_token_covers_the_changesets_content()
    {
        await using var host = await StartAsync();
        using var agent = Agent(host);
        var changeset = Guid.NewGuid();
        var existing = DeterministicId.Create(Namespace, "existing");
        await ApplyAsync(host, Plan(Author("existing", "Existing").ToJsonString(), changeset, publish: false));
        var body = new JsonObject { ["plan"] = Plan(Author("named", "Named").ToJsonString(), changeset, publish: true) };
        (await agent.PostJson("plans/apply", body.DeepClone())).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");

        // An edit of another entry in the changeset between the dry run and the real call makes the token stale.
        var dry = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token")!;
        (await host.Authoring.PatchJson($"entries/{existing}", new JsonObject
        {
            ["set"] = new JsonObject { ["name"] = "Edited" },
            ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");

        // So does adding an entry.
        var dry2 = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token2 = dry2.Header("Aronia-Confirm-Token")!;
        var added = Guid.Parse(await Entries.CreateAsync(host, Entries.Author("Added").With("changeset", changeset)));
        (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token2)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");

        // An unchanged changeset accepts the token and publishes everything in it.
        var dry3 = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token3 = dry3.Header("Aronia-Confirm-Token")!;
        var applied = (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token3)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        foreach (var entry in new[] { existing, added, DeterministicId.Create(Namespace, "named") })
        {
            Assert.True(await PublishedVersionsAsync(host, entry) > 0, $"entry {entry} was not published");
        }
    }

    [Fact]
    public async Task A_publishing_runs_confirm_token_covers_the_changesets_content()
    {
        await using var host = await StartAsync(new()
        {
            ["Aronia:Plans:DryRunStepLimit"] = "3",
            ["Aronia:Plans:ChunkSize"] = "2",
        });
        using var agent = Agent(host);
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Open" })).Id;
        var existing = Guid.Parse(await Entries.CreateAsync(host, Entries.Author("Existing").With("changeset", changeset)));
        var steps = string.Join(",", Enumerable.Range(0, 5).Select(i => Author($"r{i}", $"Author {i}").ToJsonString()));
        var body = new JsonObject { ["plan"] = Plan(steps, changeset, publish: true) };
        (await agent.PostJson("plans/apply", body.DeepClone())).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");

        var dry = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token")!;
        (await host.Authoring.PatchJson($"entries/{existing}", new JsonObject
        {
            ["set"] = new JsonObject { ["name"] = "Edited" },
            ["changeset"] = changeset,
        })).Expect(HttpStatusCode.OK);
        (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));

        var dry2 = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var token2 = dry2.Header("Aronia-Confirm-Token")!;
        var added = Guid.Parse(await Entries.CreateAsync(host, Entries.Author("Added").With("changeset", changeset)));
        (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", token2)))
            .Problem(HttpStatusCode.Conflict, "conflict", "approvalStale");
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.runs"));

        var dry3 = (await agent.PostJson("plans/apply?dryRun=true", body.DeepClone())).Expect(HttpStatusCode.OK);
        var accepted = (await agent.PostJson("plans/apply", body.DeepClone(), r => r.Headers.Add("Aronia-Confirm-Token", dry3.Header("Aronia-Confirm-Token")!)))
            .Expect(HttpStatusCode.Accepted).Json;
        await host.Services.GetRequiredService<RunProcessor>().RunPendingAsync(Ct);
        var run = (await host.Authoring.GetJson($"runs/{accepted["run"]!["id"]!}")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("succeeded", (string?)run["state"]);
        Assert.True((bool)run["result"]!["published"]!);
        foreach (var entry in new[] { existing, added }.Concat(Enumerable.Range(0, 5).Select(i => DeterministicId.Create(Namespace, $"r{i}"))))
        {
            Assert.True(await PublishedVersionsAsync(host, entry) > 0, $"entry {entry} was not published");
        }
    }

    [Fact]
    public async Task A_child_drafted_while_a_publishing_plan_runs_is_projected_under_the_plans_new_path()
    {
        await using var host = await StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var section = Guid.Parse(await Routes.PageAsync(host, "guides", root.ToString()));
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Rename section" })).Id;
        (await Routes.SlugAsync(host, section.ToString(), "manuals", changeset.ToString())).Expect(HttpStatusCode.OK);
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var child = DeterministicId.Create(Namespace, "child");
        var createInput = new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Id = child,
            Parent = new EntryRef(section),
            Changeset = draftChangeset,
            Fields = new JsonObject { ["slug"] = "child", ["heading"] = "Child", ["publishedOn"] = "2027-03-01" },
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var writer = executor.RunInTransactionAsync(catalog.Get(typeof(CreateEntry)), host.Actor, createInput, async (ctx, token) =>
        {
            await ctx.StepAsync(new CreateEntryHandler(), createInput, token);
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }, Ct);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var applying = host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = ManyAuthorsPlan(changeset, publish: true) });
        Assert.True(await WaitUntilWaitsForDraftRoutesAsync(host, applying), "the plan didn't wait for the late draft's projection lock");
        release.TrySetResult();
        await writer.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var applied = (await applying.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        Assert.Equal("/manuals/child", await DraftPathAsync(host, child, draftChangeset));
    }

    [Fact]
    public async Task An_anchored_page_drafted_while_a_publishing_plan_runs_is_projected_under_the_moved_prefix()
    {
        await using var host = await StartAsync();
        var category = await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "category",
            ["fields"] = new JsonObject { ["name"] = "Bikes", ["slug"] = "bikes" },
        });
        await Entries.CreateAndPublishAsync(host, new JsonObject
        {
            ["type"] = "product",
            ["site"] = "main",
            ["fields"] = new JsonObject { ["slug"] = "roadster", ["name"] = "Roadster", ["category"] = category },
        });
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Rename category" })).Id;
        (await Routes.SlugAsync(host, category, "cycles", changeset.ToString())).Expect(HttpStatusCode.OK);
        var draftChangeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Draft" })).Id;
        var product = DeterministicId.Create(Namespace, "draft-product");
        var createInput = new CreateEntry
        {
            Type = "product",
            Site = "main",
            Id = product,
            Changeset = draftChangeset,
            Fields = new JsonObject { ["slug"] = "draft", ["name"] = "Draft", ["category"] = category },
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var writer = executor.RunInTransactionAsync(catalog.Get(typeof(CreateEntry)), host.Actor, createInput, async (ctx, token) =>
        {
            await ctx.StepAsync(new CreateEntryHandler(), createInput, token);
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }, Ct);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var applying = host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = ManyAuthorsPlan(changeset, publish: true) });
        Assert.True(await WaitUntilWaitsForDraftRoutesAsync(host, applying), "the plan didn't wait for the late draft's projection lock");
        release.TrySetResult();
        await writer.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var applied = (await applying.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        Assert.Equal("/products/cycles/draft", await DraftPathAsync(host, product, draftChangeset));
    }

    [Fact]
    public async Task Steady_writers_drafting_below_a_page_a_plan_renames_have_the_new_path_after_it_publishes()
    {
        await using var host = await StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var section = Guid.Parse(await Routes.PageAsync(host, "guides", root.ToString()));
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "Rename section" })).Id;
        (await Routes.SlugAsync(host, section.ToString(), "manuals", changeset.ToString())).Expect(HttpStatusCode.OK);
        var draftChangesets = new[]
        {
            (await host.ExecuteAsync(new CreateChangeset { Title = "Draft A" })).Id,
            (await host.ExecuteAsync(new CreateChangeset { Title = "Draft B" })).Id,
        };
        var held = DeterministicId.Create(Namespace, "s0");
        var plan = ManyAuthorsPlan(changeset, publish: true);
        IStorageSession? holder = null;
        Task<Reply> applying;
        if (SqliteTestStorage.Selected)
        {
            applying = host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan });
        }
        else
        {
            holder = await host.Services.GetRequiredService<IStorage>().BeginAsync(Ct);
            await holder.Content.LockEntryAsync(held, Ct);
            applying = host.Authoring.PostJson("plans/apply", new JsonObject { ["plan"] = plan });
            await WaitForLockWaitAsync(host);
        }

        var created = new System.Collections.Concurrent.ConcurrentBag<(Guid Id, Guid Layer, string Slug)>();
        try
        {
            var writers = Enumerable.Range(0, draftChangesets.Length).Select(async w =>
            {
                for (var i = 0; i < 8; i++)
                {
                    var slug = $"w{w}-{i}";
                    var id = Guid.Parse(await Entries.CreateAsync(host,
                        Entries.LandingPage(slug, $"Writer {w} {i}", "main", section.ToString()).With("changeset", draftChangesets[w])));
                    created.Add((id, draftChangesets[w], slug));
                }
            });
            await Task.WhenAll(writers);
        }
        finally
        {
            if (holder is not null)
            {
                await holder.RollbackAsync(Ct);
                await holder.DisposeAsync();
            }
        }
        var applied = (await applying.WaitAsync(TimeSpan.FromSeconds(60), Ct)).Expect(HttpStatusCode.OK).Json;
        Assert.True((bool)applied["published"]!);
        Assert.Equal(16, created.Count);
        foreach (var (id, layer, slug) in created)
        {
            Assert.Equal($"/manuals/{slug}", await DraftPathAsync(host, id, layer));
        }
    }


    [Fact]
    public async Task Plans_creating_pages_beside_single_creates_in_one_changeset_never_retry_or_fail()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "Postgres's advisory and placement locks can deadlock; SQLite has one writer.");
        var logs = new RetryLogs();
        // A plan holds its changeset for its whole transaction, and a create can queue behind two: on a slow machine longer than
        // a write waits by default. Only a hang is stopped here, since retries and deadlocks are what this is about.
        await using var host = await StartAsync(new() { ["Aronia:Storage:EntriesWait"] = "00:05:00" }, logs, commandTimeout: 600);
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var parents = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            parents.Add(await Routes.PageAsync(host, $"s{i}", root.ToString()));
        }
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "d" })).Id;
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var plans = Enumerable.Range(0, 2).Select(async n =>
        {
            for (var round = 0; round < 4; round++)
            {
                var steps = new JsonArray([.. Enumerable.Range(0, 60).Select(i => (JsonNode)new JsonObject
                {
                    ["create"] = "landingPage",
                    ["site"] = "main",
                    ["key"] = $"k{n}-{round}-{i}",
                    ["parent"] = parents[(n == 0 ? i : 60 - i) % 6],
                    ["fields"] = new JsonObject { ["slug"] = $"k{n}-{round}-{i}", ["heading"] = "h", ["publishedOn"] = "2027-03-01" },
                })]);
                var reply = await host.Authoring.PostJson("plans/apply", new JsonObject
                {
                    ["plan"] = new JsonObject
                    {
                        ["version"] = 1,
                        ["namespace"] = Guid.NewGuid().ToString(),
                        ["changeset"] = new JsonObject { ["title"] = "d", ["id"] = changeset.ToString() },
                        ["publish"] = false,
                        ["steps"] = steps,
                    },
                });
                if (reply.Status != HttpStatusCode.OK)
                {
                    failures.Add(reply.Json.ToJsonString());
                }
            }
        });
        var singles = Enumerable.Range(0, 3).Select(async n =>
        {
            for (var i = 0; i < 40; i++)
            {
                var reply = await host.Authoring.PostJson("entries",
                    Entries.LandingPage($"w{n}-{i}", "h", "main", parents[(i + n) % 6]).With("changeset", changeset));
                if ((int)reply.Status >= 300)
                {
                    failures.Add(reply.Json.ToJsonString());
                }
            }
        });
        await Task.WhenAll(plans.Concat(singles));
        // The whole problems: Assert.Empty cuts them off before the reason.
        Assert.True(failures.IsEmpty, string.Join("\n", failures));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("Retrying", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, message => message.Contains("gave up waiting", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publishing_a_changed_heading_does_not_wait_for_an_open_plan_that_created_a_page()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "SQLite has one writer: a publish or save waits for the open transaction itself.");
        await using var host = await StartAsync();
        var root = Guid.Parse(await Routes.PageAsync(host, "home"));
        var other = await Routes.PageAsync(host, "other", root.ToString());
        var edited = await Routes.PageAsync(host, "edited", root.ToString());
        var changeset = (await host.ExecuteAsync(new CreateChangeset { Title = "plan" })).Id;
        (await host.Authoring.PatchJson($"entries/{other}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "x" } }))
            .Expect(HttpStatusCode.OK);
        var input = new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Parent = new EntryRef(root),
            Changeset = changeset,
            Fields = new JsonObject { ["slug"] = "n", ["heading"] = "n", ["publishedOn"] = "2027-03-01" },
        };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = host.Services.GetRequiredService<OperationExecutor>();
        var catalog = host.Services.GetRequiredService<OperationCatalog>();
        var open = executor.RunInTransactionAsync(catalog.Get(typeof(CreateEntry)), host.Actor, input, async (ctx, token) =>
        {
            await ctx.StepAsync(new CreateEntryHandler(), input, token);
            ready.TrySetResult();
            await release.Task.WaitAsync(token);
        }, Ct);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var publish = host.Authoring.PostJson($"entries/{other}/publish", null);
        var save = host.Authoring.PatchJson($"entries/{edited}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "y" } });
        var both = Task.WhenAll(publish, save);
        try
        {
            var finished = await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(30), Ct)) == both;
            Assert.True(finished, "publishing a changed heading or saving a third page waited for an open plan's transaction");
        }
        finally
        {
            release.TrySetResult();
            await open.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        (await publish.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK);
        (await save.WaitAsync(TimeSpan.FromSeconds(30), Ct)).Expect(HttpStatusCode.OK);
    }

}
