using System.Net;
using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.TestModel;
using Aronia.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aronia.IntegrationTests;

/// <summary>
/// A retry with a confirm token returns the first result when the entry is named by a path the first call took away
/// (docs/spec/06-api.md#dry-runs).
/// </summary>
public sealed class ConfirmTokenPathTests
{
    private const string Path = "entries/main:%2Fb";
    private const string Header = "Aronia-Confirm-Token";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Action<HttpRequestMessage> Confirm(string token, string? key = null) => request =>
    {
        request.Headers.Add(Header, token);
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }
    };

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

    private static async Task<string> TokenForAsync(AroniaTestHost host, string url = $"{Path}/unpublish", JsonObject? body = null) =>
        (await host.Authoring.PostJson(url + "?dryRun=true", body?.DeepClone())).Expect(HttpStatusCode.OK).Header(Header)!;

    private static void IsRepeatOf(Reply first, Reply retry)
    {
        retry.Expect(HttpStatusCode.OK);
        Assert.Equal("true", retry.Header("Aronia-Repeated"));
        Assert.True(JsonNode.DeepEquals(first.Json, retry.Json), $"{first.Json.ToJsonString()} was repeated as {retry.Json.ToJsonString()}");
    }

    [Fact]
    public async Task A_retry_repeats_when_the_first_call_took_the_path_away_and_after_another_page_took_it()
    {
        var (host, _, root, _) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);

        IsRepeatOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token)));

        var other = await Routes.PageAsync(host, "b", root);
        IsRepeatOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token)));
        Assert.Equal(other, await Routes.EntryAtAsync(host, "/b"));
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }

    [Fact]
    public async Task A_dry_run_by_id_then_real_call_and_retry_by_path_repeats()
    {
        var (host, _, _, page) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host, $"entries/{page}/unpublish");
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);

        IsRepeatOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token)));
    }

    [Fact]
    public async Task A_move_named_by_entry_and_parent_paths_repeats()
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        var section = await Routes.PageAsync(host, "section", root);
        var body = new JsonObject { ["parent"] = "main:/section" };
        var token = await TokenForAsync(host, $"{Path}/move", body);
        var first = (await host.Authoring.PostJson($"{Path}/move", (JsonObject)body.DeepClone(), Confirm(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/section/b"));

        IsRepeatOf(first, await host.Authoring.PostJson($"{Path}/move", (JsonObject)body.DeepClone(), Confirm(token)));
    }

    [Fact]
    public async Task After_use_another_path_or_another_body_is_not_answered_with_the_first_result()
    {
        var (host, _, root, _) = await StartAsync();
        await using var disposing = host;
        await Routes.PageAsync(host, "c", root);
        var token = await TokenForAsync(host);
        (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);

        (await host.Authoring.PostJson("entries/main:%2Fc/unpublish", null, Confirm(token)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badConfirmToken");
        (await host.Authoring.PostJson($"{Path}/unpublish", new JsonObject { ["locales"] = new JsonArray("en") }, Confirm(token)))
            .Problem(HttpStatusCode.NotFound, "not_found", "route");
    }

    [Fact]
    public async Task Another_body_for_a_live_path_is_refused_as_a_bad_confirm_token()
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        var sibling = await Routes.PageAsync(host, "c", root);
        var body = new JsonObject { ["after"] = "main:/c" };
        var token = await TokenForAsync(host, $"{Path}/move", body);
        var first = (await host.Authoring.PostJson($"{Path}/move", (JsonObject)body.DeepClone(), Confirm(token))).Expect(HttpStatusCode.OK);
        Assert.Equal(page, await Routes.EntryAtAsync(host, "/b"));
        Assert.Equal([sibling, page], await Routes.ChildrenInOrderAsync(host, root));

        (await host.Authoring.PostJson($"{Path}/move", new JsonObject { ["before"] = "main:/c" }, Confirm(token)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badConfirmToken");
        Assert.Equal([sibling, page], await Routes.ChildrenInOrderAsync(host, root));
    }

    [Fact]
    public async Task An_unused_token_does_not_bind_to_another_page_at_the_same_path()
    {
        var (host, _, root, page) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);
        var away = await Routes.PageAsync(host, "away", root);
        (await Routes.MoveAsync(host, page, new JsonObject { ["parent"] = away })).Expect(HttpStatusCode.OK);
        var other = await Routes.PageAsync(host, "b", root);

        (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token)))
            .Problem(HttpStatusCode.BadRequest, "usage", "badConfirmToken");
        Assert.Equal(other, await Routes.EntryAtAsync(host, "/b"));
    }

    [Fact]
    public async Task A_retry_by_an_actor_who_may_not_run_the_operation_any_more_is_refused()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);
        (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);
        host.Services.GetRequiredService<PathControl>().Refuse = true;

        (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token)))
            .Problem(HttpStatusCode.Forbidden, "refused", "missingPermission");
    }

    [Fact]
    public async Task Of_two_calls_at_once_the_second_is_answered_with_the_first_result_while_a_preparer_holds_it()
    {
        var (host, held, _, _) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);

        var arrived = held.HoldNext();
        var second = host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token));
        await arrived;
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);
        held.Release();

        IsRepeatOf(first, await second);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }

    [Fact]
    public async Task A_call_that_commits_while_another_resolves_the_path_is_what_the_other_is_answered_with()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);
        var operation = host.Executor.Catalog.Find("entries.unpublish")!;
        Task<OperationOutcome> RunAsync() => host.Executor.BindAndRunAsync(operation, new JsonObject { ["entry"] = "main:/b" },
            new ExecutionOptions(host.Actor) { ConfirmToken = token }, Ct);
        OperationOutcome? first = null;
        host.Services.GetRequiredService<PathControl>().BeforeResolving = async () => first = await RunAsync();

        var second = await RunAsync();

        Assert.False(first!.Repeated);
        Assert.True(second.Repeated);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }

    [Fact]
    public async Task A_used_token_with_a_new_idempotency_key_repeats_by_path()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        var token = await TokenForAsync(host);
        var first = (await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token))).Expect(HttpStatusCode.OK);

        IsRepeatOf(first, await host.Authoring.PostJson($"{Path}/unpublish", null, Confirm(token, "new-key")));
    }

    [Fact]
    public async Task AgentTools_repeats_an_operation_by_path_with_a_used_token()
    {
        var (host, _, _, _) = await StartAsync();
        await using var disposing = host;
        var operation = host.Executor.Catalog.Find("entries.unpublish")!;
        var dry = await AgentTools.RunAsync(host.Executor, host.Actor, operation, new JsonObject { ["entry"] = "main:/b" }, true, null, Ct);
        var first = await AgentTools.RunAsync(host.Executor, host.Actor, operation, new JsonObject { ["entry"] = "main:/b" }, false, dry.ConfirmToken, Ct);
        Assert.False(first.Repeated);

        var second = await AgentTools.RunAsync(host.Executor, host.Actor, operation, new JsonObject { ["entry"] = "main:/b" }, false, dry.ConfirmToken, Ct);

        Assert.True(second.Repeated);
        Assert.Equal(1, await Database.CountEventsAsync(host, "entry.unpublished"));
    }
}
