using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Aronia.Content;
using Aronia.Operations;
using Aronia.Operations.Changesets;
using Aronia.Operations.Entries;
using Aronia.Operations.Tokens;
using Aronia.Problems;
using Aronia.Testing;
using Aronia.TestModel;

namespace Aronia.IntegrationTests;

public sealed record RaceOperation : IOperation<RaceResult>
{
    public string? Value { get; init; }
}

public sealed record RaceResult(string Value);

public sealed class RaceControl
{
    /// <summary>The handler refuses from now on.</summary>
    public bool Refuse { get; set; }

    /// <summary>Runs when the policy is asked about the probe after its handler has refused: in the second look at the key.</summary>
    public Action? OnSecondLook { get; set; }

    public bool Refused { get; set; }
}

/// <summary>The default policy, which tells <see cref="RaceControl"/> when the executor looks a refused call's key up again.</summary>
internal sealed class RacePolicy(RaceControl control) : IOperationPolicy
{
    private readonly DefaultOperationPolicy _default = new();

    public ValueTask<Problem?> AuthorizeAsync(Actor actor, OperationDescriptor operation, object input, CancellationToken cancellationToken)
    {
        if (input is RaceOperation or AbandonChangeset && control.Refused)
        {
            control.OnSecondLook?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
        }
        return _default.AuthorizeAsync(actor, operation, input, cancellationToken);
    }
}

internal sealed class RaceOperationHandler(RaceControl control) : IOperationHandler<RaceOperation, RaceResult>
{
    public ValueTask<RaceResult> Handle(RaceOperation op, OperationContext ctx, CancellationToken ct)
    {
        control.Refused = control.Refuse;
        return control.Refuse
            ? throw Fail.Refused(RefusedReason.MissingPermission, "The probe refuses.", "Ask someone who may.")
            : new(new RaceResult(op.Value ?? "probe"));
    }
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(RaceOperation))]
[JsonSerializable(typeof(RaceResult))]
public sealed partial class RaceJson : JsonSerializerContext;

/// <summary>
/// Holds one real call of an operation where it has already looked its idempotency key up and found nothing, and checked its
/// confirm token: in a preparer, before its transaction. What runs meanwhile commits first.
/// </summary>
internal sealed class HeldCall(string operation) : IOperationPreparer
{
    private TaskCompletionSource? _arrived;
    private TaskCompletionSource? _release;

    public string Operation => operation;

    /// <summary>Holds the next real call; completes when it is held.</summary>
    public Task HoldNext()
    {
        _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _arrived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
    }

    public void Release() => _release!.TrySetResult();

    public async ValueTask<object?> PrepareAsync(object input, PreparationContext context, CancellationToken cancellationToken)
    {
        if (!context.DryRun && Interlocked.Exchange(ref _arrived, null) is { } arrived)
        {
            arrived.SetResult();
            await _release!.Task.WaitAsync(TimeSpan.FromSeconds(60), cancellationToken);
        }
        return null;
    }
}

/// <summary>
/// Two calls with one idempotency key or one confirm token, where the second looked it up before the first committed and then
/// fails on what the first did (docs/spec/06-api.md#concurrency-and-idempotency).
/// </summary>
public sealed class IdempotencyRaceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly OperationDescriptor ProbeDescriptor = OperationDescriptor.Create<RaceOperation, RaceResult, RaceOperationHandler>(
        new OperationMetadata("raceProbe.run", Effect.Write, Scopes.ContentWrite, "A probe for idempotency tests.", false), null);

    private static async Task<(AroniaTestHost Host, HeldCall Abandon, HeldCall Probe)> StartAsync(HeldCall? replacePart = null)
    {
        var replace = replacePart ?? new HeldCall("entries.replacePart");
        var abandon = new HeldCall("changesets.abandon");
        var probe = new HeldCall("raceProbe.run");
        var host = await AroniaTestHost.StartAsync<TestModel.TestModel>(cms =>
        {
            cms.AddSite<MainSite>().AddSite<DocsSite>().AddJob<NotifyJob, NotifyInput>();
            cms.Services.AddSingleton<HandlerProbe>();
            cms.Services.AddSingleton<RaceControl>();
            cms.Services.AddSingleton<IOperationPolicy, RacePolicy>();
            cms.Services.AddSingleton<IOperationPreparer>(replace);
            cms.Services.AddSingleton<IOperationPreparer>(abandon);
            cms.Services.AddSingleton<IOperationPreparer>(probe);
            cms.AddOperations([ProbeDescriptor], services => services.AddTransient<RaceOperationHandler>(), RaceJson.Default);
        });
        return (host, abandon, probe);
    }

    private static async Task<Guid> ChangesetAsync(AroniaTestHost host, string title = "Race") =>
        (await host.ExecuteAsync(new CreateChangeset { Title = title })).Id;

    private static Task<OperationOutcome> RunAsync(AroniaTestHost host, IOperation<ChangesetView> operation, string? key, string? token = null,
        CancellationToken? cancellationToken = null) =>
        host.Executor.RunAsync(host.Executor.Catalog.Get(operation.GetType()), operation,
            new ExecutionOptions(host.Actor) { IdempotencyKey = key, ConfirmToken = token }, cancellationToken ?? Ct);

    private static async Task<string?> ConfirmTokenAsync(AroniaTestHost host, IOperation<ChangesetView> operation) =>
        (await host.Executor.RunAsync(host.Executor.Catalog.Get(operation.GetType()), operation, new ExecutionOptions(host.Actor, DryRun: true), Ct)).ConfirmToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_call_that_lost_returns_the_first_result(bool oneToken)
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        var firstToken = await ConfirmTokenAsync(host, abandon);
        var secondToken = oneToken ? firstToken : await ConfirmTokenAsync(host, abandon);

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, "one-key", secondToken);
        await arrived;
        var first = await RunAsync(host, abandon, "one-key", firstToken);
        held.Release();
        var replay = await second;

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(((ChangesetView)first.Result!).Id, ((ChangesetView)replay.Result!).Id);
        Assert.Equal(ChangesetStates.Abandoned, ((ChangesetView)replay.Result!).State);
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task ExecuteConfirmedAsync_returns_the_first_result_when_its_real_call_lost()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        var options = new ExecutionOptions(host.Actor) { IdempotencyKey = "one-key" };

        var arrived = held.HoldNext();
        var second = host.Executor.ExecuteConfirmedAsync(abandon, options, Ct);
        await arrived;
        var first = await host.Executor.ExecuteConfirmedAsync(abandon, options, Ct);
        held.Release();

        Assert.Equal(first.Id, (await second).Id);
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task Over_http_the_call_that_lost_gets_the_first_answer_as_a_replay()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var changeset = await ChangesetAsync(host);
        var url = $"changesets/{changeset}/abandon";
        static void Key(HttpRequestMessage request) => request.Headers.Add("Idempotency-Key", "one-key");
        async Task<Action<HttpRequestMessage>> ConfirmedAsync()
        {
            var dry = (await host.Authoring.PostJson(url + "?dryRun=true", null)).Expect(HttpStatusCode.OK);
            var token = dry.Header("Aronia-Confirm-Token")!;
            return request =>
            {
                Key(request);
                request.Headers.Add("Aronia-Confirm-Token", token);
            };
        }
        var firstHeaders = await ConfirmedAsync();
        var secondHeaders = await ConfirmedAsync();

        var arrived = held.HoldNext();
        var second = host.Authoring.PostJson(url, null, secondHeaders);
        await arrived;
        var first = (await host.Authoring.PostJson(url, null, firstHeaders)).Expect(HttpStatusCode.OK);
        held.Release();
        var replay = (await second).Expect(HttpStatusCode.OK);

        Assert.Equal("true", replay.Header("Aronia-Idempotent-Replay"));
        Assert.Equal(first.Json["id"]!.ToString(), replay.Json["id"]!.ToString());
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task A_token_revoked_meanwhile_is_not_given_the_stored_result()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var token = await host.ExecuteAsync(new CreateToken { Name = "Deploy", Kind = "service", Scopes = ["content:read", "content:write"], Roles = ["editor"] });
        using var deploy = host.CreateAuthoringClient(token.Secret);
        var url = $"changesets/{await ChangesetAsync(host)}/abandon";
        async Task<Action<HttpRequestMessage>> ConfirmedAsync()
        {
            var dry = (await deploy.PostJson(url + "?dryRun=true", null)).Expect(HttpStatusCode.OK);
            var confirm = dry.Header("Aronia-Confirm-Token");
            return request =>
            {
                request.Headers.Add("Idempotency-Key", "one-key");
                if (confirm is not null)
                {
                    request.Headers.Add("Aronia-Confirm-Token", confirm);
                }
            };
        }
        var firstHeaders = await ConfirmedAsync();
        var secondHeaders = await ConfirmedAsync();

        var arrived = held.HoldNext();
        var second = deploy.PostJson(url, null, secondHeaders);
        await arrived;
        (await deploy.PostJson(url, null, firstHeaders)).Expect(HttpStatusCode.OK);
        await host.ExecuteAsync(new RevokeToken { Token = token.Token.Id });
        held.Release();

        (await second).Expect(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_failure_stands_when_nothing_is_stored_under_the_key()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };

        var firstToken = await ConfirmTokenAsync(host, abandon);
        var secondToken = await ConfirmTokenAsync(host, abandon);

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, "its-own-key", secondToken);
        await arrived;
        await RunAsync(host, abandon, "another-key", firstToken);
        held.Release();

        var problem = (await Assert.ThrowsAsync<ProblemException>(() => second)).Problem;
        Assert.Equal("changesetNotOpen", problem.Reason);
    }

    [Fact]
    public async Task A_different_request_under_the_key_is_told_the_key_is_taken()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var one = new AbandonChangeset { Changeset = await ChangesetAsync(host, "One") };
        var other = new AbandonChangeset { Changeset = await ChangesetAsync(host, "Other") };

        var oneToken = await ConfirmTokenAsync(host, one);
        var heldToken = await ConfirmTokenAsync(host, other);
        var otherToken = await ConfirmTokenAsync(host, other);

        var arrived = held.HoldNext();
        var second = RunAsync(host, other, "one-key", heldToken);
        await arrived;
        await RunAsync(host, one, "one-key", oneToken);
        await RunAsync(host, other, key: null, otherToken);
        held.Release();

        var problem = (await Assert.ThrowsAsync<ProblemException>(() => second)).Problem;
        Assert.Equal("idempotencyKeyReused", problem.Reason);
    }

    [Fact]
    public async Task A_cancelled_call_stays_cancelled()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var firstToken = await ConfirmTokenAsync(host, abandon);
        var secondToken = await ConfirmTokenAsync(host, abandon);

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, "one-key", secondToken, cancel.Token);
        await arrived;
        await RunAsync(host, abandon, "one-key", firstToken);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Theory]
    [InlineData("one-key", 0)]
    [InlineData("another-key", 1)]
    public async Task A_refusal_is_recorded_only_for_a_call_that_ends_refused(string firstKey, int refusals)
    {
        var (host, _, held) = await StartAsync();
        await using var disposing = host;
        var control = host.Services.GetRequiredService<RaceControl>();
        var operation = new RaceOperation { Value = "same" };

        var arrived = held.HoldNext();
        var second = host.Executor.ExecuteAsync(operation, new ExecutionOptions(host.Actor) { IdempotencyKey = "one-key" }, Ct);
        await arrived;
        await host.Executor.ExecuteAsync(operation, new ExecutionOptions(host.Actor) { IdempotencyKey = firstKey }, Ct);
        control.Refuse = true;
        held.Release();

        if (refusals == 0)
        {
            Assert.Equal("same", (await second).Value);
        }
        else
        {
            Assert.Equal(ProblemCode.Refused, (await Assert.ThrowsAsync<ProblemException>(() => second)).Problem.Code);
        }
        Assert.Equal(refusals, await Database.CountEventsAsync(host, "operation.refused"));
    }

    [Fact]
    public async Task A_refusal_is_recorded_when_the_caller_goes_away_during_the_second_look()
    {
        var (host, _, _) = await StartAsync();
        await using var disposing = host;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var control = host.Services.GetRequiredService<RaceControl>();
        var looked = false;
        control.Refuse = true;
        control.OnSecondLook = () =>
        {
            looked = true;
            cancel.Cancel();
        };

        var problem = (await Assert.ThrowsAsync<ProblemException>(() =>
            host.Executor.ExecuteAsync(new RaceOperation { Value = "same" }, new ExecutionOptions(host.Actor) { IdempotencyKey = "one-key" }, cancel.Token))).Problem;

        Assert.True(looked);
        Assert.Equal(ProblemCode.Refused, problem.Code);
        Assert.Equal(1, await Database.CountEventsAsync(host, "operation.refused"));
    }

    [Fact]
    public async Task The_first_result_is_given_without_personal_data_to_an_actor_it_is_withheld_from()
    {
        var held = new HeldCall("entries.replacePart");
        var (host, _, _) = await StartAsync(held);
        await using var disposing = host;
        var author = await Entries.CreateAsync(host, Entries.Author("Kari"));
        var entry = new EntryRef(Guid.Parse(author));
        var read = await host.ExecuteAsync(new GetEntry { Entry = entry });
        var replace = new ReplacePart
        {
            Entry = entry,
            Locale = "invariant",
            Fields = new JsonObject { ["name"] = "Kari", ["email"] = "kari@example.com" },
            BaseRevision = read.Sys.Revision,
        };
        var withheld = host.Actor with { WithholdsPersonalData = true };

        var arrived = held.HoldNext();
        var second = host.Executor.ExecuteAsync(replace, new ExecutionOptions(withheld) { IdempotencyKey = "one-key" }, Ct);
        await arrived;
        var first = await host.Executor.ExecuteAsync(replace, new ExecutionOptions(host.Actor) { IdempotencyKey = "one-key" }, Ct);
        held.Release();

        Assert.Contains("kari@example.com", JsonSerializer.Serialize(first.Entry.Fields), StringComparison.Ordinal);
        Assert.DoesNotContain("kari@example.com", JsonSerializer.Serialize((await second).Entry.Fields), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_one_confirm_token_and_no_key_the_call_that_lost_returns_the_first_result()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        var token = await ConfirmTokenAsync(host, abandon);

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, key: null, token);
        await arrived;
        var first = await RunAsync(host, abandon, key: null, token);
        held.Release();
        var repeat = await second;

        Assert.False(first.Repeated);
        Assert.True(repeat.Repeated);
        Assert.Equal(((ChangesetView)first.Result!).Id, ((ChangesetView)repeat.Result!).Id);
        Assert.Equal(1, await Database.CountEventsAsync(host, "changeset.abandoned"));
    }

    [Fact]
    public async Task Over_http_the_call_that_lost_with_one_confirm_token_is_answered_as_a_repeat()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var url = $"changesets/{await ChangesetAsync(host)}/abandon";
        var dry = (await host.Authoring.PostJson(url + "?dryRun=true", null)).Expect(HttpStatusCode.OK);
        var token = dry.Header("Aronia-Confirm-Token")!;
        void Confirmed(HttpRequestMessage request) => request.Headers.Add("Aronia-Confirm-Token", token);

        var arrived = held.HoldNext();
        var second = host.Authoring.PostJson(url, null, Confirmed);
        await arrived;
        var first = (await host.Authoring.PostJson(url, null, Confirmed)).Expect(HttpStatusCode.OK);
        held.Release();
        var repeat = (await second).Expect(HttpStatusCode.OK);

        Assert.Equal("true", repeat.Header("Aronia-Repeated"));
        Assert.Equal(first.Json["id"]!.ToString(), repeat.Json["id"]!.ToString());
    }

    [Fact]
    public async Task A_failure_stands_when_the_confirm_token_was_not_used()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        var firstToken = await ConfirmTokenAsync(host, abandon);
        var secondToken = await ConfirmTokenAsync(host, abandon);

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, key: null, secondToken);
        await arrived;
        await RunAsync(host, abandon, key: null, firstToken);
        held.Release();

        Assert.Equal("changesetNotOpen", (await Assert.ThrowsAsync<ProblemException>(() => second)).Problem.Reason);
    }

    [Fact]
    public async Task A_cancel_during_the_second_look_at_a_confirm_token_leaves_the_calls_own_failure()
    {
        var (host, held, _) = await StartAsync();
        await using var disposing = host;
        var control = host.Services.GetRequiredService<RaceControl>();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var abandon = new AbandonChangeset { Changeset = await ChangesetAsync(host) };
        var token = await ConfirmTokenAsync(host, abandon);
        var looked = false;

        var arrived = held.HoldNext();
        var second = RunAsync(host, abandon, key: null, token, cancel.Token);
        await arrived;
        await RunAsync(host, abandon, key: null, token);
        control.Refused = true;
        control.OnSecondLook = () =>
        {
            looked = true;
            cancel.Cancel();
        };
        held.Release();

        Assert.Equal("changesetNotOpen", (await Assert.ThrowsAsync<ProblemException>(() => second)).Problem.Reason);
        Assert.True(looked);
    }
}
