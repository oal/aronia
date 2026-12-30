using System.Text.Json.Nodes;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Problems;
using Microsoft.Extensions.Time.Testing;

namespace Aronia.IntegrationTests;

/// <summary>The confirmation flow the host-side tool surfaces share: dry run, token, ask, recheck, refusal and timeout.</summary>
public sealed class AgentConfirmationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record ProbeOperation(string Value) : IOperation<string>;

    private sealed class ProbeHandler : IOperationHandler<ProbeOperation, string>
    {
        public ValueTask<string> Handle(ProbeOperation operation, OperationContext context, CancellationToken cancellationToken) => ValueTask.FromResult(operation.Value);
    }

    private static OperationDescriptor Operation(Effect effect, bool destructive = false) =>
        OperationDescriptor.Create<ProbeOperation, string, ProbeHandler>(
            new OperationMetadata("probe.run", effect, "content:write", "A probe.", false) { Destructive = destructive }, null);

    private static Actor CurrentActor() => Actor.LocalDeveloper("test");

    private static ProblemException NeedsConfirmation() => new(new Problem
    {
        Code = ProblemCode.NeedsConfirmation, Reason = "confirmTokenRequired", Title = "The operation needs confirming", Detail = "Needs confirming.",
    });

    [Fact]
    public async Task An_ask_first_call_dry_runs_then_rechecks_the_actor_and_runs_with_the_token()
    {
        var dry = new OperationOutcome("dry", true) { ConfirmToken = "ct_1", ConfirmTokenExpires = DateTimeOffset.UtcNow.AddMinutes(10) };
        var real = new OperationOutcome("done", false);
        var calls = new List<(bool DryRun, string? Token, Actor Actor)>();
        var events = new List<string>();
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            calls.Add((dryRun, token, actor));
            events.Add(dryRun ? "dry" : token is null ? "real" : "confirmed");
            return Task.FromResult(dryRun ? dry : real);
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var step = await flow.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], dryRun: false, confirmToken: null,
            ask: prompt =>
            {
                Assert.Equal("ct_1", prompt.Token);
                Assert.Same(dry, prompt.DryRun);
                return ct => Task.FromResult(ConfirmationAnswer.Accepted);
            },
            recheck: (actor, ct) =>
            {
                events.Add("recheck");
                return Task.FromResult(actor with { Name = "rechecked" });
            },
            cancellationToken: Ct);

        var ran = Assert.IsType<ConfirmationStep.Ran>(step);
        Assert.True(ran.FromConfirmation);
        Assert.Same(real, ran.Outcome);
        Assert.Equal(["dry", "recheck", "confirmed"], events);
        Assert.Equal([(true, (string?)null), (false, (string?)"ct_1")], calls.Select(c => (c.DryRun, c.Token)));
        Assert.Equal("rechecked", calls[1].Actor.Name);
    }

    [Fact]
    public async Task A_declined_question_and_a_host_that_cannot_ask_end_with_the_dry_run_and_no_real_call()
    {
        var dry = new OperationOutcome("dry", true) { ConfirmToken = "ct_2", ConfirmTokenExpires = DateTimeOffset.UtcNow.AddMinutes(10) };
        var calls = 0;
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            calls++;
            return Task.FromResult(dry);
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var declined = await flow.RunAsync(CurrentActor(), Operation(Effect.Destructive), [], false, null,
            ask: prompt => ct => Task.FromResult(ConfirmationAnswer.Declined), cancellationToken: Ct);
        var declinedStep = Assert.IsType<ConfirmationStep.Declined>(declined);
        Assert.Equal("ct_2", declinedStep.Prompt.Token);
        Assert.Equal(1, calls);

        var unasked = await flow.RunAsync(CurrentActor(), Operation(Effect.Destructive), [], false, null,
            ask: _ => null, cancellationToken: Ct);
        var askedStep = Assert.IsType<ConfirmationStep.Asked>(unasked);
        Assert.Equal("ct_2", askedStep.Prompt.Token);
        Assert.Same(dry, askedStep.Prompt.DryRun);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Explicit_dry_run_or_confirm_token_never_calls_ask()
    {
        var calls = new List<(bool DryRun, string? Token)>();
        var asked = 0;
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            calls.Add((dryRun, token));
            return Task.FromResult(new OperationOutcome(dryRun ? "dry" : "done", dryRun) { ConfirmToken = dryRun ? "ct_dry" : null });
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));
        Func<ConfirmationPrompt, ConfirmationQuestion?> ask = prompt =>
        {
            asked++;
            return ct => Task.FromResult(ConfirmationAnswer.Accepted);
        };

        var dry = Assert.IsType<ConfirmationStep.Ran>(await flow.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], dryRun: true, confirmToken: null, ask, cancellationToken: Ct));
        Assert.True(dry.Outcome.DryRun);
        Assert.False(dry.FromConfirmation);
        var confirmed = Assert.IsType<ConfirmationStep.Ran>(await flow.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], dryRun: false, confirmToken: "ct_existing", ask, cancellationToken: Ct));
        Assert.False(confirmed.Outcome.DryRun);
        Assert.False(confirmed.FromConfirmation);
        Assert.Equal(0, asked);
        Assert.Equal([(true, (string?)null), (false, (string?)"ct_existing")], calls);
    }

    [Fact]
    public async Task A_dry_run_without_a_token_runs_the_real_call_and_a_refusal_can_keep_its_own_problem()
    {
        var refusal = NeedsConfirmation();
        var calls = new List<(bool DryRun, string? Token)>();
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            calls.Add((dryRun, token));
            if (calls.Count == 1)
            {
                throw refusal;
            }
            return Task.FromResult(new OperationOutcome(dryRun ? "dry" : "done", dryRun));
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var step = await flow.RunAsync(CurrentActor(), Operation(Effect.Write), [], false, null,
            ask: _ => null, rerunAfterRefusedWithoutToken: true, cancellationToken: Ct);
        var ran = Assert.IsType<ConfirmationStep.Ran>(step);
        Assert.True(ran.FromConfirmation);
        Assert.Equal("done", ran.Outcome.Result);
        Assert.Equal([(false, (string?)null), (true, (string?)null), (false, (string?)null)], calls.Select(c => (c.DryRun, c.Token)));

        calls.Clear();
        var kept = await Assert.ThrowsAsync<ProblemException>(() => flow.RunAsync(
            CurrentActor(), Operation(Effect.Write), [], false, null,
            ask: _ => null, rerunAfterRefusedWithoutToken: false, cancellationToken: Ct));
        Assert.Same(refusal, kept);
        Assert.Equal([(false, (string?)null), (true, (string?)null)], calls.Select(c => (c.DryRun, c.Token)));
    }

    [Fact]
    public async Task An_ask_first_tokenless_real_call_refused_for_confirmation_asks_again_and_can_return_a_prompt()
    {
        var refusal = NeedsConfirmation();
        var calls = new List<(bool DryRun, string? Token)>();
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            calls.Add((dryRun, token));
            if (dryRun)
            {
                return Task.FromResult(calls.Count == 1
                    ? new OperationOutcome("dry", true)
                    : new OperationOutcome("dry", true) { ConfirmToken = "ct_retry", ConfirmTokenExpires = DateTimeOffset.UtcNow.AddMinutes(10) });
            }
            throw refusal;
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var step = await flow.RunAsync(CurrentActor(), Operation(Effect.Publish), [], false, null,
            ask: _ => null, rerunAfterRefusedWithoutToken: false, cancellationToken: Ct);
        var asked = Assert.IsType<ConfirmationStep.Asked>(step);
        Assert.Equal("ct_retry", asked.Prompt.Token);
        Assert.Equal([(true, (string?)null), (false, (string?)null), (true, (string?)null)], calls.Select(c => (c.DryRun, c.Token)));

        // When the second dry run still issues no token, the original refusal stands rather than looping.
        var keptCalls = new List<bool>();
        var noToken = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
        {
            keptCalls.Add(dryRun);
            if (dryRun)
            {
                return Task.FromResult(new OperationOutcome("dry", true));
            }
            throw refusal;
        }, new FakeTimeProvider(DateTimeOffset.UtcNow));
        var kept = await Assert.ThrowsAsync<ProblemException>(() => noToken.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], false, null,
            ask: _ => null, rerunAfterRefusedWithoutToken: false, cancellationToken: Ct));
        Assert.Same(refusal, kept);
        Assert.Equal([true, false, true], keptCalls);
    }

    [Fact]
    public async Task A_non_ask_first_refusal_with_a_token_asks_and_accepting_rechecks_before_the_confirmed_call()
    {
        var refusal = NeedsConfirmation();
        var dry = new OperationOutcome("dry", true) { ConfirmToken = "ct_2", ConfirmTokenExpires = DateTimeOffset.UtcNow.AddMinutes(10) };
        var real = new OperationOutcome("done", false);

        async Task<(ConfirmationStep Step, List<string> Events, List<Actor> Actors)> RunAsync(ConfirmationAnswer? answer)
        {
            var events = new List<string>();
            var actors = new List<Actor>();
            var calls = 0;
            var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
            {
                calls++;
                actors.Add(actor);
                if (calls == 1)
                {
                    events.Add("refused");
                    throw refusal;
                }
                events.Add(dryRun ? "dry" : "confirmed");
                return Task.FromResult(dryRun ? dry : real);
            }, new FakeTimeProvider(DateTimeOffset.UtcNow));
            var step = await flow.RunAsync(
                CurrentActor() with { Name = "original" }, Operation(Effect.Write), [], false, null,
                ask: prompt => answer is { } value ? ct => Task.FromResult(value) : null,
                recheck: (actor, ct) =>
                {
                    events.Add("recheck");
                    return Task.FromResult(actor with { Name = "rechecked" });
                },
                rerunAfterRefusedWithoutToken: false,
                cancellationToken: Ct);
            return (step, events, actors);
        }

        var (askedStep, askedEvents, _) = await RunAsync(null);
        var asked = Assert.IsType<ConfirmationStep.Asked>(askedStep);
        Assert.Equal("ct_2", asked.Prompt.Token);
        Assert.Equal(["refused", "dry"], askedEvents);

        var (acceptedStep, acceptedEvents, actors) = await RunAsync(ConfirmationAnswer.Accepted);
        Assert.Same(real, Assert.IsType<ConfirmationStep.Ran>(acceptedStep).Outcome);
        Assert.Equal(["refused", "dry", "recheck", "confirmed"], acceptedEvents);
        Assert.Equal(["original", "original", "rechecked"], actors.Select(a => a.Name));
    }

    [Fact]
    public async Task The_confirmation_deadline_starts_after_the_surface_prepares_its_question()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
            Task.FromResult(new OperationOutcome("dry", true) { ConfirmToken = "ct_4", ConfirmTokenExpires = clock.GetUtcNow().AddMinutes(10) }), clock);

        var problem = await Assert.ThrowsAsync<ProblemException>(() => flow.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], false, null,
            ask: prompt =>
            {
                // Work the surface does before its question starts (serializing the dry run) does not spend the token's life.
                clock.Advance(OperationExecutor.ConfirmTokenLifetime);
                return ct =>
                {
                    Assert.False(ct.IsCancellationRequested);
                    clock.Advance(OperationExecutor.ConfirmTokenLifetime);
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(ConfirmationAnswer.Accepted);
                };
            }, cancellationToken: Ct));
        Assert.Equal("confirmationTimeout", problem.Problem.Reason);
    }

    [Fact]
    public async Task A_confirmation_question_ends_with_confirmation_timeout_after_the_token_lifetime()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var flow = new AgentConfirmation((actor, operation, input, dryRun, token, ct) =>
            Task.FromResult(new OperationOutcome("dry", true) { ConfirmToken = "ct_3", ConfirmTokenExpires = clock.GetUtcNow().AddMinutes(10) }), clock);

        var problem = await Assert.ThrowsAsync<ProblemException>(() => flow.RunAsync(
            CurrentActor(), Operation(Effect.Publish), [], false, null,
            ask: prompt => async ct =>
            {
                clock.Advance(OperationExecutor.ConfirmTokenLifetime);
                await Task.Delay(Timeout.Infinite, ct);
                return ConfirmationAnswer.Accepted;
            }, cancellationToken: Ct));
        Assert.Equal(ProblemCode.Unavailable, problem.Problem.Code);
        Assert.Equal("confirmationTimeout", problem.Problem.Reason);
    }
}
