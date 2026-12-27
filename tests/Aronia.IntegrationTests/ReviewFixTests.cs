using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Storage;
using Aronia.TestStorage;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The M2-C review findings: each test fails without its fix.</summary>
public sealed class ReviewFixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Tag(string label) => new() { ["type"] = "tag", ["fields"] = new JsonObject { ["label"] = label } };

    [Fact]
    public async Task Concurrent_term_parents_that_make_a_cycle_cannot_both_publish()
    {
        await using var host = await Hosts.StartAsync();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var a = await Entries.CreateAndPublishAsync(host, Tag("Alpha"));
            var b = await Entries.CreateAndPublishAsync(host, Tag("Beta"));
            // Each write's cycle check reads the other's uncommitted reference rows as absent, so both usually pass.
            var writes = await Task.WhenAll(
                host.Authoring.PatchJson($"entries/{a}", new JsonObject { ["set"] = new JsonObject { ["parent"] = b } }),
                host.Authoring.PatchJson($"entries/{b}", new JsonObject { ["set"] = new JsonObject { ["parent"] = a } }));
            if (writes.Any(w => w.Status != HttpStatusCode.OK))
            {
                if (SqliteTestStorage.Selected)
                {
                    // One writes after the other there, so the second write is refused already.
                    var second = Assert.Single(writes, w => w.Status != HttpStatusCode.OK).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
                    Assert.Contains("cycle", (string?)second["detail"], StringComparison.Ordinal);
                    return;
                }
                continue;
            }
            (await host.Authoring.PostJson($"entries/{a}/publish")).Expect(HttpStatusCode.OK);
            var refused = (await host.Authoring.PostJson($"entries/{b}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
            Assert.Contains("cycle", (string?)refused["detail"], StringComparison.Ordinal);
            return;
        }
        Assert.Fail("The two writes never ran concurrently.");
    }

    /// <summary>A policy that throws a bug-class exception whenever one changeset is published.</summary>
    private sealed class ThrowingPolicy : IOperationPolicy
    {
        public Guid? Poisoned { get; set; }

        public ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken) =>
            input is PublishChangeset publish && publish.Changeset == Poisoned
                ? throw new InvalidOperationException("A bug in a module.")
                : ValueTask.FromResult<Problem?>(null);
    }

    [Fact]
    public async Task A_changeset_that_always_throws_backs_off_fails_after_some_attempts_and_never_blocks_the_next()
    {
        var policy = new ThrowingPolicy();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.AddSingleton<IOperationPolicy>(policy);
        });
        var (_, pages) = await Cs.PagesAsync(host, "a", "b");
        var publisher = host.Services.GetRequiredService<DueWorkPublisher>();
        var at = host.Clock.GetUtcNow().AddHours(1).ToString("O");

        var poisoned = await Cs.CreateAsync(host, "Poisoned");
        (await Cs.PatchAsync(host, pages[0], poisoned, new JsonObject { ["heading"] = "Never" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{poisoned}/schedule", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK);
        var next = await Cs.CreateAsync(host, "Next");
        (await Cs.PatchAsync(host, pages[1], next, new JsonObject { ["heading"] = "Published" })).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"changesets/{next}/schedule", new JsonObject { ["publishAt"] = at })).Expect(HttpStatusCode.OK);
        policy.Poisoned = Guid.Parse(poisoned);
        host.Clock.Advance(TimeSpan.FromHours(1));

        // One tick: the poisoned changeset is put back to retry later, and the one due after it publishes.
        Assert.Equal(2, await publisher.RunDueAsync(Ct));
        Assert.Equal("scheduled", (string?)(await Cs.GetAsync(host, poisoned))["state"]);
        Assert.Equal("published", (string?)(await Cs.GetAsync(host, next))["state"]);
        Assert.Equal(0, await publisher.RunDueAsync(Ct));

        for (var attempt = 2; attempt <= DueWorkPublisher.MaxAttempts; attempt++)
        {
            host.Clock.Advance(DueWorkPublisher.Backoff(attempt - 1));
            Assert.Equal(1, await publisher.RunDueAsync(Ct));
        }
        var failed = await Cs.GetAsync(host, poisoned);
        Assert.Equal("failed", (string?)failed["state"]);
        Assert.DoesNotContain("A bug in a module.", (string?)failed["failure"]!["detail"] ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_decimal_with_more_digits_than_decimal_holds_is_refused_and_ranges_compare_exactly()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));
        var patch = (JsonNode price) => host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["price"] = price } });

        (await patch("1.00000000000000000000000000001")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        (await patch("12345678901234567890123456789012")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
        Assert.Equal("19.9", (string?)(await patch("19.90")).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["price"]);
        Assert.Equal("0.0000000000000000000000000001", (string?)(await patch(JsonValue.Create(1e-28m))).Expect(HttpStatusCode.OK).Json["entry"]!["fields"]!["price"]);

        // As a double this equals the maximum (1000); as a decimal it is above it.
        (await patch("1000.0000000000000000000001")).Expect(HttpStatusCode.OK);
        (await host.Authoring.PostJson($"entries/{page}/publish")).Problem(HttpStatusCode.UnprocessableEntity, "validation", "fieldInvalid");
    }

    [Fact]
    public async Task Concurrent_first_writes_of_one_agent_share_one_changeset()
    {
        await using var host = await Hosts.StartAsync();
        var (_, pages) = await Cs.PagesAsync(host, "a", "b", "c", "d", "e", "f");
        using var agent = host.CreateAuthoringClient();
        agent.DefaultRequestHeaders.Add("Aronia-Client", "Claude");
        agent.DefaultRequestHeaders.Add("Aronia-Agent", "true");

        var replies = await Task.WhenAll(pages.Select(p => agent.PatchJson($"entries/{p}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "By the agent" } })));
        foreach (var reply in replies)
        {
            reply.Expect(HttpStatusCode.OK);
        }
        Assert.Single(replies.Select(r => (string?)r.Json["target"]!["changeset"]!["id"]).Distinct());
    }

    [Fact]
    public async Task The_executor_retries_an_operation_after_a_deadlock()
    {
        var faults = new FaultyStorage.Faults();
        await using var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<TestModel.MainSite>().AddSite<TestModel.DocsSite>();
            cms.Services.AddSingleton<IStorage>(sp => new FaultyStorage(TestDb.StorageOf(sp), faults));
        });
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        faults.NextCommit = TestDb.TransientFailure();
        var reply = (await host.Authoring.PatchJson($"entries/{page}", new JsonObject { ["set"] = new JsonObject { ["heading"] = "Retried" } })).Expect(HttpStatusCode.OK);
        Assert.Null(faults.NextCommit);
        Assert.Equal("Retried", (string?)reply.Json["entry"]!["fields"]!["heading"]);
        Assert.Equal("Retried", (string?)(await Cs.EntryAsync(host, page))["fields"]!["heading"]);
    }

    [Fact]
    public async Task Renamed_enum_members_are_read_and_written_as_their_current_key()
    {
        await using var host = await Hosts.StartAsync();
        var page = await Entries.CreateAsync(host, Entries.LandingPage("home", site: "main"));

        // Input with the member's earlier key is stored with the current one.
        var written = (await host.Authoring.PatchJson($"entries/{page}", new JsonObject
        {
            ["set"] = new JsonObject { ["status"] = "live", ["history"] = new JsonArray("draft", "live") },
        })).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)written["entry"]!["fields"]!["status"]);
        Assert.Equal(["draft", "published"], written["entry"]!["fields"]!["history"]!.AsArray().Select(v => (string)v!));

        // A value stored before the rename reads as the current key, and publishes.
        await Database.ExecuteAsync(host,
            "UPDATE aronia.drafts SET data = jsonb_set(jsonb_set(data, '{status}', '\"live\"'), '{history}', '[\"live\"]') WHERE entry_id = $1::uuid", page);
        var read = await Cs.EntryAsync(host, page);
        Assert.Equal("published", (string?)read["fields"]!["status"]);
        Assert.Equal(["published"], read["fields"]!["history"]!.AsArray().Select(v => (string)v!));
        (await host.Authoring.PostJson($"entries/{page}/publish")).Expect(HttpStatusCode.OK);
        var resolved = (await host.Query.GetJson("sites/main/resolve?path=/")).Expect(HttpStatusCode.OK).Json;
        Assert.Equal("published", (string?)resolved["entry"]!["fields"]!["status"]);
    }
}
