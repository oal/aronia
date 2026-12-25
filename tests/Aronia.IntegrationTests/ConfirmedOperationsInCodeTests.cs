using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Events;
using Aronia.Jobs;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

/// <summary>What the tests' jobs and handlers saw (one per host).</summary>
public sealed class ConfirmProbe
{
    public Guid Changeset { get; set; }

    public Guid Entry { get; set; }

    public Guid? QueuedRun { get; set; }

    public Problem? Problem { get; set; }

    public Exception? Failure { get; set; }

    public ConcurrentQueue<ChangesetView> Results { get; } = new();

    public IStorageSession? HandlerSession { get; set; }

    public bool? HandlerSessionSawItsWrite { get; set; }

    public bool? HandlerSessionSawChangesetOpen { get; set; }

    public int Attempts;

    public bool FailAfter { get; set; }
}

/// <summary>Creates a changeset and an entry in it, then abandons it with a confirmed call.</summary>
public sealed class CreateThenAbandonJob(ConfirmProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.create-and-abandon", null) { MaxAttempts = 1 };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        try
        {
            var changeset = await context.ExecuteAsync(new CreateChangeset { Title = "Import" }, cancellationToken);
            var entry = await context.ExecuteAsync(new CreateEntry
            {
                Type = "landingPage",
                Site = "main",
                Changeset = changeset.Id,
                Fields = new JsonObject { ["slug"] = "imported", ["heading"] = "Imported", ["publishedOn"] = "2027-03-01" },
            }, cancellationToken);
            probe.Changeset = changeset.Id;
            probe.Entry = entry.Entry.Id;
            probe.Results.Enqueue(await context.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = changeset.Id }, cancellationToken));
        }
        catch (Exception ex)
        {
            probe.Failure = ex;
        }
        return null;
    }
}

/// <summary>Creates a changeset and an entry in it, then tries to abandon it with the plain call.</summary>
public sealed class PlainAbandonJob(ConfirmProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.plain-abandon", null) { MaxAttempts = 1 };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        var changeset = await context.ExecuteAsync(new CreateChangeset { Title = "Import" }, cancellationToken);
        var entry = await context.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Changeset = changeset.Id,
            Fields = new JsonObject { ["slug"] = "imported", ["heading"] = "Imported", ["publishedOn"] = "2027-03-01" },
        }, cancellationToken);
        probe.Changeset = changeset.Id;
        probe.Entry = entry.Entry.Id;
        try
        {
            await context.ExecuteAsync(new AbandonChangeset { Changeset = changeset.Id }, cancellationToken);
        }
        catch (ProblemException ex)
        {
            probe.Problem = ex.Problem;
        }
        return null;
    }
}

/// <summary>Abandons the changeset named by its input with a confirmed call.</summary>
public sealed class AbandonExistingJob(ConfirmProbe probe) : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.abandon-existing", null) { MaxAttempts = 1 };

    public static System.Text.Json.Serialization.Metadata.JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public async Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        try
        {
            probe.Results.Enqueue(await context.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = input!.Entry }, cancellationToken));
        }
        catch (ProblemException ex)
        {
            probe.Problem = ex.Problem;
        }
        catch (Exception ex)
        {
            probe.Failure = ex;
        }
        return null;
    }
}

/// <summary>Abandons the changeset named by its input, then fails its first run so the scheduler retries it with the same idempotency key.</summary>
public sealed class RetryAbandonJob(ConfirmProbe probe) : IJob<NotifyInput>
{
    public static JobDefinition Definition => new("test.retry-abandon", null) { MaxAttempts = 2 };

    public static System.Text.Json.Serialization.Metadata.JsonTypeInfo<NotifyInput> InputType => HandlerTestJson.Default.NotifyInput;

    public async Task<JsonNode?> RunAsync(JobContext context, NotifyInput? input, CancellationToken cancellationToken)
    {
        try
        {
            probe.Results.Enqueue(await context.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = input!.Entry }, cancellationToken, context.Run.Id.ToString()));
            if (Interlocked.Increment(ref probe.Attempts) == 1)
            {
                throw new InvalidOperationException("Failing after abandoning, so the scheduler retries the run.");
            }
        }
        catch (ProblemException ex)
        {
            probe.Problem = ex.Problem;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            probe.Failure = ex;
        }
        return null;
    }
}

/// <summary>Creates an author with a confirmed call that needs no confirmation.</summary>
public sealed class ConfirmedCreateJob(ConfirmProbe probe) : IJob
{
    public static JobDefinition Definition => new("test.confirmed-create", null) { MaxAttempts = 1 };

    public async Task<JsonNode?> RunAsync(JobContext context, CancellationToken cancellationToken)
    {
        try
        {
            var created = await context.ExecuteConfirmedAsync(new CreateEntry { Type = "author", Fields = new JsonObject { ["name"] = "Kari" } }, cancellationToken);
            probe.Entry = created.Entry.Id;
        }
        catch (Exception ex)
        {
            probe.Failure = ex;
        }
        return null;
    }
}

/// <summary>Abandons the changeset in the probe with a confirmed call.</summary>
public sealed class AbandoningHandler(ConfirmProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.abandon-handler", ["entry.created"]) { Types = ["author"], MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        try
        {
            probe.Results.Enqueue(await context.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = probe.Changeset }, cancellationToken, context.IdempotencyKey));
        }
        catch (Exception ex)
        {
            probe.Failure = ex;
        }
    }
}

/// <summary>Writes a queued job in its session, then abandons the changeset in the probe with a confirmed call.</summary>
public sealed class WritingThenAbandoningHandler(ConfirmProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.writing-abandon-handler", ["entry.created"]) { Types = ["author"], MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken)
    {
        try
        {
            probe.HandlerSession = context.Session;
            probe.QueuedRun = (await context.Jobs.QueueAsync<NotifyJob, NotifyInput>(new(e.Event.EntryId!.Value), ct: cancellationToken)).Run;
            probe.Results.Enqueue(await context.ExecuteConfirmedAsync(new AbandonChangeset { Changeset = probe.Changeset }, cancellationToken, context.IdempotencyKey));
        }
        catch (Exception ex)
        {
            probe.Failure = ex;
            return;
        }
        if (probe.FailAfter)
        {
            throw new InvalidOperationException("Failing after the confirmed call, as asked.");
        }
    }
}

/// <summary>On an author's creation, queues a job that abandons the changeset in the probe.</summary>
public sealed class QueueAbandonHandler(ConfirmProbe probe) : IEventHandler
{
    public static EventHandlerDefinition Definition => new("test.queue-abandon", ["entry.created"]) { Types = ["author"], MaxAttempts = 1 };

    public async Task HandleAsync(EventHandlerContext context, LoggedEvent e, CancellationToken cancellationToken) =>
        await context.Jobs.QueueAsync<AbandonExistingJob, NotifyInput>(new(probe.Changeset), ct: cancellationToken);
}

/// <summary>
/// Operations run from jobs and event handlers that need a confirm token: the contexts' ExecuteConfirmedAsync runs the dry
/// run and then the real call with its token, without exposing either.
/// </summary>
public sealed class ConfirmedOperationsInCodeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<AroniaTestHost> StartAsync(Action<Hosting.AroniaBuilder> configure, Dictionary<string, string?>? configuration = null) =>
        AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>();
            cms.Services.AddSingleton<ConfirmProbe>();
            cms.Services.AddSingleton<HandlerProbe>();
            configure(cms);
        }, configuration: configuration);

    private static Dictionary<string, string?> Grant(string user, string role = "admin")
    {
        var key = user.Replace('.', '-').Replace(':', '-');
        return new Dictionary<string, string?>
        {
            [$"Aronia:Access:Grants:{key}:User"] = user,
            [$"Aronia:Access:Grants:{key}:Roles:0"] = role,
        };
    }

    private static Dictionary<string, string?> WithGrant(Dictionary<string, string?>? configuration, string user, string role = "admin")
    {
        configuration ??= [];
        foreach (var (name, value) in Grant(user, role))
        {
            configuration[name] = value;
        }
        return configuration;
    }

    private static async Task<(Guid Changeset, Guid Entry)> ChangesetWithEntryAsync(AroniaTestHost host)
    {
        var changeset = await host.ExecuteAsync(new CreateChangeset { Title = "Import" });
        var entry = await host.ExecuteAsync(new CreateEntry
        {
            Type = "landingPage",
            Site = "main",
            Changeset = changeset.Id,
            Fields = new JsonObject { ["slug"] = "imported", ["heading"] = "Imported", ["publishedOn"] = "2027-03-01" },
        });
        return (changeset.Id, entry.Entry.Id);
    }

    private static IDisposable DuringDryRun(string operation, string actor, Func<Activity, Task> action)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OperationExecutor.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == $"aronia {operation}" && activity.GetTagItem("aronia.dry_run") is true
                    && activity.GetTagItem("aronia.actor") as string == actor)
                {
                    action(activity).GetAwaiter().GetResult();
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    [Fact]
    public async Task A_job_abandons_a_changeset_it_created()
    {
        await using var host = await StartAsync(cms => cms.AddJob<CreateThenAbandonJob>(), Grant("system:test.create-and-abandon"));
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<CreateThenAbandonJob>(ct: Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        Assert.Null(probe.Failure);
        var result = Assert.Single(probe.Results);
        Assert.Equal(ChangesetStates.Abandoned, result.State);
        Assert.Equal(ChangesetStates.Abandoned, (await host.ExecuteAsync(new GetChangeset { Changeset = probe.Changeset })).State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", probe.Entry));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.drafts WHERE changeset_id = $1", probe.Changeset));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task Plain_ExecuteAsync_still_asks_for_confirmation_from_a_job()
    {
        await using var host = await StartAsync(cms => cms.AddJob<PlainAbandonJob>(), Grant("system:test.plain-abandon"));
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<PlainAbandonJob>(ct: Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        Assert.NotNull(probe.Problem);
        Assert.Equal(ProblemCode.NeedsConfirmation.WireName(), probe.Problem.Code.WireName());
        Assert.Equal("confirmTokenRequired", probe.Problem.Reason);
        Assert.Contains("ExecuteConfirmedAsync", probe.Problem.Hint, StringComparison.Ordinal);
        Assert.Equal(ChangesetStates.Open, (await host.ExecuteAsync(new GetChangeset { Changeset = probe.Changeset })).State);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", probe.Entry));
        Assert.Equal(0, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task A_job_without_the_permission_is_still_refused_by_ExecuteConfirmedAsync()
    {
        await using var host = await StartAsync(cms => cms.AddJob<AbandonExistingJob, NotifyInput>());
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<AbandonExistingJob, NotifyInput>(new(changeset), ct: Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        Assert.NotNull(probe.Problem);
        Assert.Equal(ProblemCode.Refused.WireName(), probe.Problem.Code.WireName());
        Assert.Equal("missingPermission", probe.Problem.Reason);
        Assert.Empty(probe.Results);
        Assert.Equal(ChangesetStates.Open, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(0, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task An_operation_that_needs_no_confirmation_runs_through_ExecuteConfirmedAsync()
    {
        await using var host = await StartAsync(cms => cms.AddJob<ConfirmedCreateJob>(), Grant("system:test.confirmed-create"));
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<ConfirmedCreateJob>(ct: Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        Assert.Null(probe.Failure);
        Assert.NotEqual(Guid.Empty, probe.Entry);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", probe.Entry));
        Assert.Equal("system:test.confirmed-create", await Database.ScalarTextAsync(host, "SELECT actor->>'id' FROM aronia.events WHERE entry_id = $1 LIMIT 1", probe.Entry));
    }

    [Fact]
    public async Task A_change_between_the_dry_run_and_the_call_is_a_conflict_that_changes_nothing()
    {
        await using var host = await StartAsync(cms => cms.AddJob<AbandonExistingJob, NotifyInput>(), Grant("system:test.abandon-existing"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        using var listener = DuringDryRun("changesets.abandon", "system:test.abandon-existing", async _ =>
        {
            await host.ExecuteAsync(new UpdateEntry
            {
                Entry = new(entry),
                Locale = "en",
                Changeset = changeset,
                Set = new JsonObject { ["heading"] = "Changed after the dry run" },
            });
        });

        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<AbandonExistingJob, NotifyInput>(new(changeset), ct: Ct);
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        Assert.Null(probe.Failure);
        Assert.NotNull(probe.Problem);
        Assert.Equal("conflict", probe.Problem.Code.WireName());
        Assert.Equal("approvalStale", probe.Problem.Reason);
        Assert.Empty(probe.Results);
        Assert.Equal(ChangesetStates.Open, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        var read = await host.ExecuteAsync(new GetEntry { Entry = new(entry), Locale = "en", Changeset = changeset });
        Assert.Equal("Changed after the dry run", (string?)read.Fields["heading"]);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(0, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task A_retried_run_with_the_same_idempotency_key_returns_the_first_result()
    {
        await using var host = await StartAsync(cms => cms.AddJob<RetryAbandonJob, NotifyInput>(), Grant("system:test.retry-abandon"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        var scheduler = host.Services.GetRequiredService<JobScheduler>();
        await host.Services.GetRequiredService<IJobQueue>().QueueAsync<RetryAbandonJob, NotifyInput>(new(changeset), ct: Ct);

        Assert.Equal(1, await scheduler.RunPendingAsync(Ct));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.retry-abandon' AND state = 'queued'"));
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await scheduler.RunPendingAsync(Ct));

        Assert.Null(probe.Failure);
        Assert.Null(probe.Problem);
        Assert.Equal(2, probe.Results.Count);
        Assert.All(probe.Results, result =>
        {
            Assert.Equal(changeset, result.Id);
            Assert.Equal(ChangesetStates.Abandoned, result.State);
        });
        Assert.Equal(2, probe.Attempts);
        Assert.Equal(ChangesetStates.Abandoned, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.retry-abandon' AND state = 'succeeded'"));
    }

    [Fact]
    public async Task A_handler_abandons_a_changeset_with_ExecuteConfirmedAsync()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<AbandoningHandler>(), Grant("system:test.abandon-handler"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Null(probe.Failure);
        var result = Assert.Single(probe.Results);
        Assert.Equal(ChangesetStates.Abandoned, result.State);
        Assert.Equal(ChangesetStates.Abandoned, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task A_handler_that_has_already_written_commits_its_confirmed_call_and_the_dry_run_leaves_nothing_behind()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<WritingThenAbandoningHandler>(), Grant("system:test.writing-abandon-handler"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        using var listener = DuringDryRun("changesets.abandon", "system:test.writing-abandon-handler", async _ =>
        {
            var session = probe.HandlerSession!;
            probe.HandlerSessionSawItsWrite = await session.Platform.GetJobRunAsync(probe.QueuedRun!.Value, CancellationToken.None) is not null;
            probe.HandlerSessionSawChangesetOpen = (await session.Content.GetChangesetAsync(changeset, CancellationToken.None))?.State == ChangesetStates.Open;
        });

        await Entries.CreateAsync(host, Entries.Author("Kari"));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Null(probe.Failure);
        Assert.True(probe.HandlerSessionSawItsWrite);
        Assert.True(probe.HandlerSessionSawChangesetOpen);
        var result = Assert.Single(probe.Results);
        Assert.Equal(ChangesetStates.Abandoned, result.State);
        Assert.Equal(ChangesetStates.Abandoned, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.notify'"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task On_SQLite_a_confirmed_call_inside_a_handler_joins_its_transaction()
    {
        Assert.SkipWhen(!SqliteTestStorage.Selected, "On Postgres an operation a handler runs commits in its own transaction (docs/spec/10-platform.md#event-handlers).");
        await using var host = await StartAsync(cms => cms.AddEventHandler<WritingThenAbandoningHandler>(), Grant("system:test.writing-abandon-handler"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        probe.FailAfter = true;
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        Assert.Equal(0, await host.RunEventHandlersAsync(cancellationToken: Ct));

        Assert.Null(probe.Failure);
        Assert.Single(probe.Results);
        Assert.Equal(ChangesetStates.Open, (await host.ExecuteAsync(new GetChangeset { Changeset = changeset })).State);
        Assert.Equal(1, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal(0, await Database.CountEventsAsync(host, "changeset.abandoned"));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.job_runs WHERE job = 'test.notify'"));
    }

    [Fact]
    public async Task The_events_carry_the_job_as_actor_and_keep_the_handler_as_origin()
    {
        await using var host = await StartAsync(cms => cms.AddEventHandler<QueueAbandonHandler>().AddJob<AbandonExistingJob, NotifyInput>(),
            WithGrant(Grant("system:test.abandon-existing"), "system:test.queue-abandon"));
        var (changeset, entry) = await ChangesetWithEntryAsync(host);
        var probe = host.Services.GetRequiredService<ConfirmProbe>();
        probe.Changeset = changeset;
        await Entries.CreateAsync(host, Entries.Author("Kari"));
        Assert.Equal(1, await host.RunEventHandlersAsync(cancellationToken: Ct));
        Assert.Equal(1, await host.Services.GetRequiredService<JobScheduler>().RunPendingAsync(Ct));

        Assert.Null(probe.Failure);
        Assert.Null(probe.Problem);
        var result = Assert.Single(probe.Results);
        Assert.Equal(ChangesetStates.Abandoned, result.State);
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT count(*) FROM aronia.entries WHERE id = $1", entry));
        Assert.Equal("system:test.abandon-existing",
            await Database.ScalarTextAsync(host, "SELECT actor->>'id' FROM aronia.events WHERE type = 'changeset.abandoned'"));
        Assert.Equal("test.queue-abandon",
            await Database.ScalarTextAsync(host, "SELECT actor->>'origin' FROM aronia.events WHERE type = 'changeset.abandoned'"));
    }
}
