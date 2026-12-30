using System.Text.Json.Nodes;
using Aronia.Cli.Host;

namespace Aronia.Cli.Tests;

/// <summary>The CLI's one confirmation sequence for the terminal and the stdio MCP server.</summary>
public sealed class ConfirmationFlowTests
{
    private static CatalogOperation Operation(string effect = "publish") => new() { Name = "probe.run", Effect = effect };

    private static CallResult Dry(string? token) => new(new JsonObject { ["dryRun"] = true }, true, token, 200);

    private static CallResult Real(string? value = "done") => new(new JsonObject { ["value"] = value }, false, null, 200);

    [Fact]
    public async Task An_ordinary_call_success_returns_done_without_the_confirmation_sequence()
    {
        var calls = 0;
        var asked = 0;
        var step = await ConfirmationFlow.RunAsync(
            Operation("write"),
            asksFirst: false,
            (dryRun, token, ct) =>
            {
                calls++;
                return Task.FromResult(Real());
            },
            new ConfirmationOptions
            {
                Ask = prompt =>
                {
                    asked++;
                    return ct => Task.FromResult(ConfirmationAnswer.Accepted);
                },
            },
            CancellationToken.None);
        var done = Assert.IsType<ConfirmationResult.Done>(step);
        Assert.False(done.ViaConfirmation);
        Assert.Equal("done", (string?)done.Result.Data?["value"]);
        Assert.Equal(1, calls);
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task A_forced_question_that_cannot_be_asked_falls_back_to_the_real_call()
    {
        var calls = new List<(bool DryRun, string? Token)>();
        var step = await ConfirmationFlow.RunAsync(
            Operation("write"),
            asksFirst: true,
            (dryRun, token, ct) =>
            {
                calls.Add((dryRun, token));
                return Task.FromResult(dryRun ? Dry(null) : Real("ran"));
            },
            new ConfirmationOptions
            {
                AskWithoutToken = true,
                Ask = _ => null,
            },
            CancellationToken.None);
        var done = Assert.IsType<ConfirmationResult.Done>(step);
        Assert.True(done.ViaConfirmation);
        Assert.Equal("ran", (string?)done.Result.Data?["value"]);
        Assert.Equal([(true, (string?)null), (false, (string?)null)], calls);
    }

    [Fact]
    public async Task A_call_the_host_refuses_for_want_of_confirmation_runs_the_dry_run_and_the_answered_call()
    {
        var calls = new List<(bool DryRun, string? Token)>();
        async Task<CallResult> Run(bool dryRun, string? token, CancellationToken ct)
        {
            await Task.Yield();
            calls.Add((dryRun, token));
            if (calls.Count == 1)
            {
                throw new CliProblemException(new CliProblem("needs_confirmation", "confirmTokenRequired", "Needs confirming."));
            }
            return dryRun ? Dry("ct_1") : Real();
        }
        var step = await ConfirmationFlow.RunAsync(
            Operation(),
            asksFirst: false,
            Run,
            new ConfirmationOptions
            {
                Ask = prompt =>
                {
                    Assert.Equal("ct_1", prompt.ConfirmToken);
                    Assert.Equal(true, (bool?)prompt.DryRun.Data?["dryRun"]);
                    return ct => Task.FromResult(ConfirmationAnswer.Accepted);
                },
            },
            CancellationToken.None);

        var done = Assert.IsType<ConfirmationResult.Done>(step);
        Assert.True(done.ViaConfirmation);
        Assert.Equal("done", (string?)done.Result.Data?["value"]);
        Assert.Equal([(false, (string?)null), (true, (string?)null), (false, (string?)"ct_1")], calls.Select(c => (c.DryRun, c.Token)));
    }

    [Fact]
    public async Task A_dry_run_without_a_token_runs_the_real_call_without_asking()
    {
        var calls = new List<(bool DryRun, string? Token)>();
        var asked = 0;
        var step = await ConfirmationFlow.RunAsync(
            Operation("publish"),
            asksFirst: true,
            (dryRun, token, ct) =>
            {
                calls.Add((dryRun, token));
                return Task.FromResult(dryRun ? Dry(null) : Real());
            },
            new ConfirmationOptions
            {
                Ask = prompt =>
                {
                    asked++;
                    return ct => Task.FromResult(ConfirmationAnswer.Accepted);
                },
            },
            CancellationToken.None);

        var done = Assert.IsType<ConfirmationResult.Done>(step);
        Assert.True(done.ViaConfirmation);
        Assert.Equal(0, asked);
        Assert.Equal([(true, (string?)null), (false, (string?)null)], calls.Select(c => (c.DryRun, c.Token)));
    }

    [Fact]
    public async Task Accepting_runs_with_the_token_and_declining_or_not_asking_hands_the_dry_run_back()
    {
        async Task<(ConfirmationResult Step, List<(bool DryRun, string? Token)> Calls)> RunWith(ConfirmationAnswer answer)
        {
            var calls = new List<(bool DryRun, string? Token)>();
            var step = await ConfirmationFlow.RunAsync(
                Operation("destructive"),
                asksFirst: true,
                (dryRun, token, ct) =>
                {
                    calls.Add((dryRun, token));
                    return Task.FromResult(dryRun ? Dry("ct_2") : Real());
                },
                new ConfirmationOptions { Ask = prompt => ct => Task.FromResult(answer) },
                CancellationToken.None);
            return (step, calls);
        }

        var (acceptedStep, acceptedCalls) = await RunWith(ConfirmationAnswer.Accepted);
        var accepted = Assert.IsType<ConfirmationResult.Done>(acceptedStep);
        Assert.Equal("done", (string?)accepted.Result.Data?["value"]);
        Assert.Equal([(true, (string?)null), (false, (string?)"ct_2")], acceptedCalls);

        var (declinedStep, declinedCalls) = await RunWith(ConfirmationAnswer.Declined);
        var declined = Assert.IsType<ConfirmationResult.Declined>(declinedStep);
        Assert.Equal("ct_2", declined.Prompt.ConfirmToken);
        Assert.Equal([(true, (string?)null)], declinedCalls);

        var (neededStep, neededCalls) = await RunWith(ConfirmationAnswer.NotAsked);
        var needed = Assert.IsType<ConfirmationResult.NeedsConfirmation>(neededStep);
        Assert.Equal("ct_2", needed.Prompt.ConfirmToken);
        Assert.Equal(true, (bool?)needed.Prompt.DryRun.Data?["dryRun"]);
        Assert.Equal([(true, (string?)null)], neededCalls);
    }

    [Fact]
    public async Task A_forced_question_may_ask_without_a_token_and_a_resolved_dry_run_finishes_without_asking()
    {
        var asked = 0;
        var calls = new List<string?>();
        var forced = await ConfirmationFlow.RunAsync(
            Operation("write"),
            asksFirst: true,
            (dryRun, token, ct) =>
            {
                calls.Add(token);
                return Task.FromResult(dryRun ? Dry(null) : Real("ran"));
            },
            new ConfirmationOptions
            {
                AskWithoutToken = true,
                Ask = prompt =>
                {
                    asked++;
                    Assert.Null(prompt.ConfirmToken);
                    return ct => Task.FromResult(ConfirmationAnswer.Accepted);
                },
            },
            CancellationToken.None);
        Assert.Equal("ran", (string?)Assert.IsType<ConfirmationResult.Done>(forced).Result.Data?["value"]);
        Assert.Equal(1, asked);
        Assert.Equal([null, null], calls);

        asked = 0;
        var resolved = Dry("never-asked");
        var shortCircuited = await ConfirmationFlow.RunAsync(
            Operation("publish"),
            asksFirst: true,
            (dryRun, token, ct) => Task.FromResult(Dry(null)),
            new ConfirmationOptions
            {
                ResolveDryRun = dry => resolved,
                Ask = prompt =>
                {
                    asked++;
                    return ct => Task.FromResult(ConfirmationAnswer.Accepted);
                },
            },
            CancellationToken.None);
        Assert.Same(resolved, Assert.IsType<ConfirmationResult.Done>(shortCircuited).Result);
        Assert.Equal(0, asked);
    }
}
