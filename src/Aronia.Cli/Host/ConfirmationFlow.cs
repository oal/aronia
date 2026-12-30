namespace Aronia.Cli.Host;

/// <summary>What the person or host said about a dry run: yes, no, or this surface can't ask.</summary>
internal enum ConfirmationAnswer
{
    Accepted,
    Declined,
    NotAsked,
}

/// <summary>A dry run that needs confirming: its operation, result and token (the token is null only when a surface forces a question).</summary>
internal sealed record ConfirmationPrompt(CatalogOperation Operation, CallResult DryRun, string? ConfirmToken);

/// <summary>What a call came to through the CLI's confirmation flow.</summary>
internal abstract record ConfirmationResult
{
    /// <summary>The call ran (or finished on its own dry run). <paramref name="ViaConfirmation"/> says the confirmation sequence ran it.</summary>
    public sealed record Done(CallResult Result, bool ViaConfirmation = false) : ConfirmationResult;

    /// <summary>The person declined.</summary>
    public sealed record Declined(ConfirmationPrompt Prompt) : ConfirmationResult;

    /// <summary>There is no terminal to ask: stop with the token for a prior --dry-run to supply.</summary>
    public sealed record NeedsConfirmation(ConfirmationPrompt Prompt) : ConfirmationResult;
}

/// <summary>The wait for an answer, prepared before its deadline starts.</summary>
internal delegate Task<ConfirmationAnswer> ConfirmationQuestion(CancellationToken cancellationToken);

/// <summary>The replaceable parts of the confirmation flow: the question and the surface's short-circuits.</summary>
internal sealed record ConfirmationOptions
{
    /// <summary>Builds the question before its deadline starts, or returns null when this surface can't ask.</summary>
    public required Func<ConfirmationPrompt, ConfirmationQuestion?> Ask { get; init; }

    /// <summary>Runs after the dry run: a non-null answer finishes the call without asking (a plan that changes nothing).</summary>
    public Func<CallResult, CallResult?>? ResolveDryRun { get; init; }

    /// <summary>Ask even when the dry run issued no token (a plan that publishes, on a terminal).</summary>
    public bool AskWithoutToken { get; init; }

    /// <summary>How long a question may wait; null keeps a terminal prompt waiting with no deadline.</summary>
    public TimeSpan? AskTimeout { get; init; }
}

/// <summary>
/// The confirmation sequence the CLI's terminal and stdio MCP server share
/// (docs/spec/08-agents.md#confirmations-versus-boundaries): an operation the catalog says needs confirmation (or a real
/// call the host refuses with <c>needs_confirmation</c>) runs its dry run; a dry run with no token runs the real call;
/// otherwise the replaceable ask decides between running with the token, declining, or handing the token back.
/// </summary>
internal static class ConfirmationFlow
{
    public static async Task<ConfirmationResult> RunAsync(
        CatalogOperation operation,
        bool asksFirst,
        Func<bool, string?, CancellationToken, Task<CallResult>> run,
        ConfirmationOptions options,
        CancellationToken cancellationToken)
    {
        if (asksFirst)
        {
            return await ConfirmAsync(operation, run, options, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            return new ConfirmationResult.Done(await run(false, null, cancellationToken).ConfigureAwait(false));
        }
        catch (CliProblemException e) when (e.Problem.Code == "needs_confirmation")
        {
            return await ConfirmAsync(operation, run, options, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<ConfirmationResult> ConfirmAsync(
        CatalogOperation operation,
        Func<bool, string?, CancellationToken, Task<CallResult>> run,
        ConfirmationOptions options,
        CancellationToken cancellationToken)
    {
        var dry = await run(true, null, cancellationToken).ConfigureAwait(false);
        if (options.ResolveDryRun?.Invoke(dry) is { } resolved)
        {
            return new ConfirmationResult.Done(resolved, ViaConfirmation: true);
        }
        if (dry.ConfirmToken is null && !options.AskWithoutToken)
        {
            // The dry run needs nothing confirmed (a move or unpublish recorded in a changeset publishes nothing): run it.
            return new ConfirmationResult.Done(await run(false, null, cancellationToken).ConfigureAwait(false), ViaConfirmation: true);
        }
        var prompt = new ConfirmationPrompt(operation, dry, dry.ConfirmToken);
        return await AskAsync(prompt, options, cancellationToken).ConfigureAwait(false) switch
        {
            ConfirmationAnswer.Accepted => new ConfirmationResult.Done(await run(false, dry.ConfirmToken, cancellationToken).ConfigureAwait(false), ViaConfirmation: true),
            ConfirmationAnswer.Declined => new ConfirmationResult.Declined(prompt),
            _ when dry.ConfirmToken is null => new ConfirmationResult.Done(await run(false, null, cancellationToken).ConfigureAwait(false), ViaConfirmation: true),
            _ => new ConfirmationResult.NeedsConfirmation(prompt),
        };
    }

    private static async Task<ConfirmationAnswer> AskAsync(ConfirmationPrompt prompt, ConfirmationOptions options, CancellationToken cancellationToken)
    {
        var question = options.Ask(prompt);
        if (question is null)
        {
            return ConfirmationAnswer.NotAsked;
        }
        if (options.AskTimeout is not { } timeout)
        {
            return await question(cancellationToken).ConfigureAwait(false);
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            return await question(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new CliProblemException(new CliProblem("unavailable", "confirmationTimeout",
                $"The person didn't answer within {timeout.TotalMinutes:0} minutes, so the question ended. Nothing changed.",
                Hint: "Ask again: the answer came too late, and the confirm token expired with the question."));
        }
    }
}
