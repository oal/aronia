using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.TestStorage;
using Aronia.Operations.Changesets;
using Aronia.Storage;
using Aronia.Testing;
using Aronia.Operations;

namespace Aronia.IntegrationTests;

/// <summary>Fixes from the M2-B review: event order per entry, unpublish keeping drafts, path swaps, the worker's retries, agents' structural changes.</summary>
public sealed class PublishPipelineFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Waits until some session of the test's database waits for a lock.</summary>
    private static async Task WaitForLockWaitAsync(AroniaTestHost host)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await Database.ScalarAsync(host, "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0)
            {
                return;
            }
            await Task.Delay(25, Ct);
        }
        throw new TimeoutException("No session started waiting for a lock.");
    }

    private static async Task<List<string>> EntryEventsAsync(AroniaTestHost host, string entry)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command("SELECT type FROM aronia.events WHERE entry_id = $1 ORDER BY tx_id, position");
        command.Bind(Guid.Parse(entry));
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var types = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            types.Add(reader.GetString(0));
        }
        return types;
    }

    [Fact]
    public async Task Consumers_see_an_entrys_events_in_write_order_when_a_changeset_publish_waits_for_an_earlier_entry()
    {
        Assert.SkipWhen(SqliteTestStorage.Selected, "With one writer, transactions commit in the order of their events.");
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var ordered = pages.Order().ToArray();
        var (first, second) = (ordered[0], ordered[1]);
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, first, cs, new JsonObject { ["summary"] = "Campaign" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, second, cs, new JsonObject { ["heading"] = "Campaign" })).Expect(HttpStatusCode.OK);

        // Someone holds the first entry, so the publish stops there after locking the changeset.
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var holder = await storage.BeginAsync(Ct);
        await holder.Content.LockEntryAsync(Guid.Parse(first), Ct);
        var publish = host.Authoring.PostJson($"changesets/{cs}/publish");
        await WaitForLockWaitAsync(host);

        // Meanwhile a shared-draft write to the second entry commits; the publish then rebases that draft.
        (await host.Authoring.PatchJson($"entries/{second}", new JsonObject { ["target"] = "shared", ["set"] = new JsonObject { ["tagline"] = "Meanwhile" } }))
            .Expect(HttpStatusCode.OK);
        await holder.RollbackAsync(Ct);
        (await publish).Expect(HttpStatusCode.OK);

        var events = await EntryEventsAsync(host, second);
        var saved = events.LastIndexOf("entry.draftSaved");
        var published = events.LastIndexOf("entry.published");
        Assert.True(saved < published, $"The draft write the publish acted on must come first: {string.Join(", ", events)}");
    }

    [Fact]
    public async Task Taking_an_entry_lock_after_the_first_write_is_refused()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var storage = host.Services.GetRequiredService<IStorage>();
        await using var session = await storage.BeginAsync(Ct);
        await session.Content.NextRevisionAsync(Guid.Parse(pages[0]), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await session.Content.LockEntryAsync(Guid.Parse(pages[0]), Ct));
    }

    [Fact]
    public async Task Unpublishing_keeps_every_drafts_changed_fields_and_publishing_again_merges_cleanly()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var page = pages[0];
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, page, cs, new JsonObject { ["summary"] = "Campaign summary" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, page, null, new JsonObject { ["tagline"] = "Shared tagline" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"entries/{page}/unpublish")).Expect(HttpStatusCode.OK);

        Assert.Equal("{summary}", await ChangedFieldsAsync(host, page, cs));
        Assert.Equal("{tagline}", await ChangedFieldsAsync(host, page, null));
        var shared = await Cs.EntryAsync(host, page);
        Assert.Equal("unpublished", (string?)shared["sys"]!["status"]);
        Assert.Equal("Heading a", (string?)shared["fields"]!["heading"]);
        Assert.Equal("Campaign summary", (string?)(await Cs.EntryAsync(host, page, cs))["fields"]!["summary"]);

        // Publishing the shared draft brings the page back; the changeset's draft gets no markers on fields it didn't touch.
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Equal("{summary}", await ChangedFieldsAsync(host, page, cs));
        Assert.Equal(0, await Database.ScalarAsync(host, "SELECT jsonb_array_length(conflicts) FROM aronia.drafts WHERE changeset_id = $1", Guid.Parse(cs)));
        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);
        var published = (await host.Query.GetJson("sites/main/resolve?path=/a")).Json["entry"]!["fields"]!;
        Assert.Equal("Campaign summary", (string?)published["summary"]);
        Assert.Equal("Shared tagline", (string?)published["tagline"]);
    }

    private static async Task<string> ChangedFieldsAsync(AroniaTestHost host, string entry, string? changeset)
    {
        await using var connection = await TestDb.OpenAsync(host.ConnectionString);
        await using var command = connection.Command(connection.Of(
            "SELECT changed_fields::text FROM aronia.drafts WHERE entry_id = $1 AND changeset_id IS NOT DISTINCT FROM $2",
            "SELECT '{' || (SELECT group_concat(value) FROM json_each(changed_fields)) || '}' FROM drafts WHERE entry_id = $1 AND changeset_id IS $2"));
        command.Bind(Guid.Parse(entry));
        command.Bind(changeset is null ? null : Guid.Parse(changeset));
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    [Fact]
    public async Task Unpublishing_an_entry_a_scheduled_changeset_drafts_doesnt_break_it()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["summary"] = "Back with a summary" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{cs}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);

        // The changeset's draft keeps its base, so the simulation sees what the publish will write: a complete page.
        (await host.Authoring.PostJson($"entries/{pages[0]}/unpublish")).Expect(HttpStatusCode.OK);
        Assert.Null(await Cs.PublishedHeadingAsync(host, "/a"));

        host.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await host.Services.GetRequiredService<DueWorkPublisher>().RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, cs))["state"]);
        var published = (await host.Query.GetJson("sites/main/resolve?path=/a")).Json["entry"]!["fields"]!;
        Assert.Equal("Heading a", (string?)published["heading"]);
        Assert.Equal("Back with a summary", (string?)published["summary"]);
    }

    [Fact]
    public async Task Two_pages_can_swap_slugs_in_one_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var cs = await Cs.CreateAsync(host);
        (await Cs.PatchAsync(host, pages[0], cs, new JsonObject { ["slug"] = "b" })).Expect(HttpStatusCode.OK);
        (await Cs.PatchAsync(host, pages[1], cs, new JsonObject { ["slug"] = "a" })).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson($"changesets/{cs}/publish")).Expect(HttpStatusCode.OK);

        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/b"));
        Assert.Equal("Heading b", await Cs.PublishedHeadingAsync(host, "/a"));
    }

    [Fact]
    public async Task The_worker_retries_a_transient_failure_and_fails_a_changeset_only_on_a_data_error()
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
        });
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var publisher = host.Services.GetRequiredService<DueWorkPublisher>();

        var first = await Cs.CreateAsync(host, "First");
        (await Cs.PatchAsync(host, pages[0], first, new JsonObject { ["heading"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{first}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));

        // A deadlock is transient: the changeset stays scheduled, and the next tick publishes it.
        faults.NextCommit = TestDb.TransientFailure();
        Assert.Equal(0, await publisher.RunDueAsync(Ct));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, first))["state"]);
        Assert.Equal(1, await publisher.RunDueAsync(Ct));
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, first))["state"]);

        // The database refusing the data fails it, with the problem recorded.
        var second = await Cs.CreateAsync(host, "Second");
        (await Cs.PatchAsync(host, pages[1], second, new JsonObject { ["heading"] = "Scheduled" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{second}/schedule", new JsonObject { ["publishAt"] = host.Clock.GetUtcNow().AddHours(1).ToString("O") }))
            .Expect(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromHours(1));
        faults.NextCommit = TestDb.RefusedData();
        Assert.Equal(1, await publisher.RunDueAsync(Ct));
        var failed = await Cs.GetAsync(host, second);
        Assert.Equal("failed", (string?)failed["state"]);
    }

    [Fact]
    public async Task An_agents_unpublish_delete_and_restore_go_to_its_changeset_unless_it_names_the_shared_target()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");

        var unpublished = (await agent.PostJson($"entries/{pages[0]}/unpublish")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("changeset", (string?)unpublished["target"]!["kind"]);
        // A delete is destructive, so an agent confirms it even when it only records it in its changeset.
        (await agent.PostJson($"entries/{pages[1]}/delete")).Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dryDelete = (await agent.PostJson($"entries/{pages[1]}/delete?dryRun=true")).Expect(HttpStatusCode.OK);
        var deleted = (await agent.PostJson($"entries/{pages[1]}/delete", null, r => r.Headers.Add("Aronia-Confirm-Token", dryDelete.Header("Aronia-Confirm-Token")!)))
            .Expect(HttpStatusCode.OK).Json;
        Assert.Equal((string?)unpublished["target"]!["changeset"]!["id"], (string?)deleted["target"]!["changeset"]!["id"]);
        // Nothing is applied yet: both pages are still live.
        Assert.Equal("Heading a", await Cs.PublishedHeadingAsync(host, "/a"));
        Assert.Equal("Heading b", await Cs.PublishedHeadingAsync(host, "/b"));
        var entries = (await Cs.GetAsync(host, (string)unpublished["target"]!["changeset"]!["id"]!))["entries"]!.AsArray();
        Assert.Equal(["delete", "unpublish"], entries.SelectMany(e => e!["changes"]!.AsArray()).Select(c => (string)c!["kind"]!).Order());

        // target "shared" applies it now.
        // Changing published content, an agent confirms with its dry run's token (the default policy for agents).
        (await agent.PostJson($"entries/{pages[0]}/unpublish", new JsonObject { ["target"] = "shared" }))
            .Problem((HttpStatusCode)428, "needs_confirmation", "confirmTokenRequired");
        var dry = (await agent.PostJson($"entries/{pages[0]}/unpublish?dryRun=true", new JsonObject { ["target"] = "shared" })).Expect(HttpStatusCode.OK);
        (await agent.PostJson($"entries/{pages[0]}/unpublish", new JsonObject { ["target"] = "shared" },
            r => r.Headers.Add("Aronia-Confirm-Token", dry.Header("Aronia-Confirm-Token")!))).Expect(HttpStatusCode.OK);
        Assert.Null(await Cs.PublishedHeadingAsync(host, "/a"));
    }

    [Fact]
    public async Task Restoring_without_a_changeset_waits_for_the_publish_lock()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a");
        (await host.Authoring.PostJson($"entries/{pages[0]}/delete")).Expect(HttpStatusCode.OK);

        var storage = host.Services.GetRequiredService<IStorage>();
        await using var publisher = await storage.BeginAsync(Ct);
        await publisher.Content.AcquirePublishLockAsync(Ct);
        var restore = host.Authoring.PostJson($"entries/{pages[0]}/restore");
        // SQLite's writers queue in the process, where the database can't say who waits.
        await (SqliteTestStorage.Selected ? Task.Delay(500, Ct) : WaitForLockWaitAsync(host));
        Assert.False(restore.IsCompleted);
        await publisher.RollbackAsync(Ct);
        (await restore).Expect(HttpStatusCode.OK);
    }
}

/// <summary>Storage whose next commit throws an exception the test chooses, or whose content store can throw one.</summary>
internal sealed class FaultyStorage(IStorage inner, FaultyStorage.Faults faults) : IStorage
{
    public sealed class Faults
    {
        public Exception? NextCommit { get; set; }

        /// <summary>Called for every content call; an exception it returns is thrown instead of the call running.</summary>
        public Func<string, object?[]?, Exception?>? OnContent { get; set; }
    }

    public IQueryStore Query => inner.Query;

    public Aronia.Events.IEventLog EventLog => inner.EventLog;

    public ValueTask MigrateAsync(CancellationToken cancellationToken) => inner.MigrateAsync(cancellationToken);

    public ValueTask<bool> IsMigratedAsync(CancellationToken cancellationToken) => inner.IsMigratedAsync(cancellationToken);

    public bool IsDataError(Exception exception) => inner.IsDataError(exception);

    public bool IsTransient(Exception exception) => inner.IsTransient(exception);

    // Not async: a session begun inside another finds that one through the caller's own context.
    public ValueTask<IStorageSession> BeginAsync(CancellationToken cancellationToken) => WrapAsync(inner.BeginAsync(cancellationToken));

    private async ValueTask<IStorageSession> WrapAsync(ValueTask<IStorageSession> session) => Wrap(await session, faults);

    public async ValueTask<IStorageSession> BeginReadAsync(CancellationToken cancellationToken) => Wrap(await inner.BeginReadAsync(cancellationToken), faults);

    private static IStorageSession Wrap(IStorageSession inner, Faults faults)
    {
        var content = DispatchProxy.Create<IContentStore, FaultyContent>();
        ((FaultyContent)(object)content).Inner = inner.Content;
        ((FaultyContent)(object)content).Faults = faults;
        return new Session(inner, content, faults);
    }

    private class FaultyContent : DispatchProxy
    {
        internal IContentStore Inner { get; set; } = null!;

        internal Faults Faults { get; set; } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (Faults.OnContent?.Invoke(targetMethod!.Name, args) is { } fault)
            {
                throw fault;
            }
            return targetMethod!.Invoke(Inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }

    private sealed class Session(IStorageSession inner, IContentStore content, Faults faults) : IStorageSession
    {
        public IContentStore Content => content;

        public ISchemaStore Schema => inner.Schema;

        public IEventStore Events => inner.Events;

        public IOperationStore Operations => inner.Operations;

        public IPlatformStore Platform => inner.Platform;

        public IIdentityStore Identity => inner.Identity;

        public IStatisticsStore Statistics => inner.Statistics;

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            if (faults.NextCommit is { } fault)
            {
                faults.NextCommit = null;
                throw fault;
            }
            return inner.CommitAsync(cancellationToken);
        }

        public ValueTask RollbackAsync(CancellationToken cancellationToken) => inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
