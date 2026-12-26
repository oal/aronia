using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Operations;
using Aronia.Problems;
using Aronia.TestModel;
using Aronia.Testing;

namespace Aronia.IntegrationTests;

internal sealed class PathControl
{
    /// <summary>The policy refuses entries.unpublish from now on.</summary>
    public bool Refuse { get; set; }

    /// <summary>Runs once, when an entries.unpublish is about to resolve its paths.</summary>
    public Func<Task>? BeforeResolving { get; set; }
}

internal sealed class PathPolicy(PathControl control) : IOperationPolicy
{
    private readonly DefaultOperationPolicy _default = new();

    public async ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken)
    {
        if (operation.Name == "entries.unpublish")
        {
            if (control.Refuse)
            {
                return Fail.Refused(RefusedReason.MissingPermission, "No longer.", "Ask someone who may.").Problem;
            }
            if (ReferenceEquals(input, IOperationPolicy.NoInput) && control.BeforeResolving is { } before)
            {
                control.BeforeResolving = null;
                await before();
            }
        }
        return await _default.AuthorizeAsync(actor, operation, input, cancellationToken);
    }
}

/// <summary>
/// A write that names its entry by path and has an idempotency key replays when it is retried, whatever has happened to the
/// path since (docs/spec/06-api.md#concurrency-and-idempotency).
/// </summary>
public sealed class IdempotencyPathTests
{
    private const string Path = "entries/main:%2Fb";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<HttpRequestMessage> Key(string key = "one-key") => request => request.Headers.Add("Idempotency-Key", key);

    private static async Task<(AroniaTestHost Host, HeldCall Unpublish, string Root, string Page)> StartAsync()
    {
        var held = new HeldCall("entries.unpublish");
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>();
            cms.Services.AddSingleton<PathControl>();
            cms.Services.AddSingleton<IOperationPolicy, PathPolicy>();
            cms.Services.AddSingleton<IOperationPreparer>(held);
        });
        var root = await Routes.PageAsync(host, "home");
        var page = await Routes.PageAsync(host, "b", root);
        return (host, held, root, page);
    }

    private static void IsReplayOf(Reply first, Reply retry)
    {
        retry.Expect(HttpStatusCode.OK);
        Assert.Equal("true", retry.Header("Aronia-Idempotent-Replay"));
        Assert.True(JsonNode.DeepEquals(first.Json, retry.Json), $"{first.Json.ToJsonString()} was replayed as {retry.Json.ToJsonString()}");
    }

    [Fact]
    public async Task A_retry_replays_when_the_first_call_took_the_path_away_and_after_another_page_took_it()
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Expect(HttpStatusCode.OK);

        IsReplayOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Key()));

        var other = await Routes.PageAsync(host, "b", root);
        IsReplayOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Key()));
        Assert.Equal(other, await Routes.EntryAtAsync(host, "/b"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }

    [Fact]
    public async Task A_move_named_by_paths_replays()
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        var section = await Routes.PageAsync(host, "section", root);
        var body = new JsonObject { ["parent"] = "main:/section" };
        var dry = (await host.Authoring.PostJson($"{Path}/move?dryRun=true", (JsonObject)body.DeepClone())).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token")!;
        var first = (await host.Authoring.PostJson($"{Path}/move", (JsonObject)body.DeepClone(), request =>
        {
            Key()(request);
            request.Headers.Add("Aronia-Confirm-Token", token);
        })).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/section/b"));

        // The key answers before the token is looked at, so a retry needs no new dry run.
        IsReplayOf(first, await host.Authoring.PostJson($"{Path}/move", (JsonObject)body.DeepClone(), Key()));
        Assert.Equal(section, (string?)first.Json["entry"]!["sys"]!["parent"]);
    }

    [Theory]
    [InlineData("another path")]
    [InlineData("by id")]
    [InlineData("another body")]
    public async Task Another_sent_input_under_the_key_is_told_the_key_is_taken(string change)
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        await Routes.PageAsync(host, "c", root);
        (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Expect(HttpStatusCode.OK);

        var retry = change switch
        {
            "another path" => await host.Authoring.PostJson("entries/main:%2Fc/unpublish", null, Key()),
            "by id" => await host.Authoring.PostJson($"entries/{page}/unpublish", null, Key()),
            _ => await host.Authoring.PostJson($"{Path}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") }, Key()),
        };

        retry.Problem(HttpStatusCode.Conflict, "conflict", "idempotencyKeyReused");
    }

    [Fact]
    public async Task A_path_under_a_key_that_was_used_with_the_id_is_another_request()
    {
        var (host, _, _, page) = await StartAsync();
        await using var disposing = host;
        (await host.Authoring.PostJson($"entries/{page}/unpublish", null, Key())).Expect(HttpStatusCode.OK);

        // The path leads nowhere by now.
        (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Problem(HttpStatusCode.Conflict, "conflict", "idempotencyKeyReused");
    }

    [Fact]
    public async Task A_retry_by_an_actor_who_may_not_run_the_operation_any_more_is_refused()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Expect(HttpStatusCode.OK);
        host.Services.GetRequiredService<PathControl>().Refuse = true;

        (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task A_path_nothing_is_published_at_stays_not_found_under_a_new_key()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;

        (await host.Authoring.PostJson("entries/main:%2Fnowhere/unpublish", null, Key())).Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Of_two_calls_at_once_the_second_is_answered_with_the_first_result()
    {
        var (host, held, _, _) = await StartAsync();
        await using var disposing = host;

        var arrived = held.HoldNext();
        var second = host.Authoring.PostJson($"{Path}/unpublish", null, Key());
        await arrived;
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Key())).Expect(HttpStatusCode.OK);
        held.Release();

        IsReplayOf(first, await second);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }

    [Fact]
    public async Task A_call_that_commits_while_another_resolves_the_path_is_what_the_other_is_answered_with()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        var operation = host.Executor.Catalog.Find("entries.unpublish")!;
        Task<OperationOutcome> RunAsync() => host.Executor.BindAndRunAsync(operation, new JsonObject { ["entry"] = "main:/b" },
            new ExecutionOptions(host.Actor) { IdempotencyKey = "one-key" }, Ct);
        OperationOutcome? first = null;
        host.Services.GetRequiredService<PathControl>().BeforeResolving = async () => first = await RunAsync();

        var second = await RunAsync();

        Assert.False(first!.Replayed);
        Assert.True(second.Replayed);
    }
}
