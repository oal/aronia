using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Problems;
using Aronia.Storage;

namespace Aronia.AspNetCore;

/// <summary>The person's answer to a confirmation question.</summary>
internal enum ConfirmationAnswer
{
    Accepted,
    Declined,
}

/// <summary>The wait for an answer, prepared before its deadline starts so serialization or a host check stays outside it.</summary>
internal delegate Task<ConfirmationAnswer> ConfirmationQuestion(CancellationToken cancellationToken);

/// <summary>A dry run that issued a confirm token, with the operation and the token's life.</summary>
internal sealed record ConfirmationPrompt(OperationDescriptor Operation, OperationOutcome DryRun, string Token, DateTimeOffset Expires);

/// <summary>What a tool call came to through the confirmation flow.</summary>
internal abstract record ConfirmationStep
{
    /// <summary>The call ran: a dry run, a real call, or a real call after confirmation when <paramref name="FromConfirmation"/>.</summary>
    public sealed record Ran(OperationOutcome Outcome, bool FromConfirmation = false) : ConfirmationStep;

    /// <summary>The dry run asked for confirmation and the surface must hand the token to the person.</summary>
    public sealed record Asked(ConfirmationPrompt Prompt) : ConfirmationStep;

    /// <summary>The person declined the dry run.</summary>
    public sealed record Declined(ConfirmationPrompt Prompt) : ConfirmationStep;
}

internal delegate Task<OperationOutcome> AgentOperationRun(Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken cancellationToken);

/// <summary>
/// The confirmation flow both host-side tool surfaces share (the remote MCP server and the admin assistant,
/// docs/spec/08-agents.md#tools): the ask-first decision from the operation's metadata, the dry run, the confirm
/// token's re-run, the ask (which the surface prepares and supplies), the question's deadline, the actor read again
/// after an answer, and the declined/pending outcomes. The surface keeps its own transport and result shape.
/// </summary>
internal sealed class AgentConfirmation
{
    private readonly AgentOperationRun _run;
    private readonly TimeProvider _clock;

    public AgentConfirmation(OperationExecutor executor, TimeProvider clock)
        : this((actor, operation, input, dryRun, confirmToken, cancellationToken) => AgentTools.RunAsync(executor, actor, operation, input, dryRun, confirmToken, cancellationToken), clock)
    {
    }

    internal AgentConfirmation(AgentOperationRun run, TimeProvider clock)
    {
        _run = run;
        _clock = clock;
    }

    public static bool AsksFirst(OperationDescriptor operation) => ConfirmationRules.AsksFirst(operation.Metadata);

    /// <summary>
    /// Runs a tool call through the flow. A call that names a dry run or token runs as asked; otherwise an operation the
    /// metadata says asks first runs its dry run, then asks; a real call refused with <c>needs_confirmation</c> runs the
    /// same way. A dry run that issues no token runs the real call unless it came after such a refusal and
    /// <paramref name="rerunAfterRefusedWithoutToken"/> is false (the assistant keeps that refusal).
    /// </summary>
    public async Task<ConfirmationStep> RunAsync(
        Actor actor,
        OperationDescriptor operation,
        JsonObject input,
        bool dryRun,
        string? confirmToken,
        Func<ConfirmationPrompt, ConfirmationQuestion?> ask,
        Func<Actor, CancellationToken, Task<Actor>>? recheck = null,
        bool rerunAfterRefusedWithoutToken = true,
        CancellationToken cancellationToken = default)
    {
        if (dryRun || confirmToken is not null)
        {
            return new ConfirmationStep.Ran(await _run(actor, operation, input, dryRun, confirmToken, cancellationToken).ConfigureAwait(false));
        }
        if (AsksFirst(operation))
        {
            return await ConfirmAsync(actor, operation, input, ask, recheck, cancellationToken, rerunAfterRefusedWithoutToken: rerunAfterRefusedWithoutToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A dry run without a confirm token runs the call.");
        }
        try
        {
            return new ConfirmationStep.Ran(await _run(actor, operation, input, false, null, cancellationToken).ConfigureAwait(false));
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.NeedsConfirmation)
        {
            var step = await ConfirmAsync(actor, operation, input, ask, recheck, cancellationToken, afterRefusal: true, rerunAfterRefusedWithoutToken)
                .ConfigureAwait(false);
            if (step is null)
            {
                throw;
            }
            return step;
        }
    }

    private async Task<ConfirmationStep?> ConfirmAsync(
        Actor actor,
        OperationDescriptor operation,
        JsonObject input,
        Func<ConfirmationPrompt, ConfirmationQuestion?> ask,
        Func<Actor, CancellationToken, Task<Actor>>? recheck,
        CancellationToken cancellationToken,
        bool afterRefusal = false,
        bool rerunAfterRefusedWithoutToken = true)
    {
        var dry = await _run(actor, operation, input, true, null, cancellationToken).ConfigureAwait(false);
        if (dry.ConfirmToken is not { } token)
        {
            if (afterRefusal && !rerunAfterRefusedWithoutToken)
            {
                return null;
            }
            try
            {
                // The policy asks for no confirmation here: run it.
                return new ConfirmationStep.Ran(await _run(actor, operation, input, false, null, cancellationToken).ConfigureAwait(false), FromConfirmation: true);
            }
            catch (ProblemException ex) when (!afterRefusal && ex.Problem.Code == ProblemCode.NeedsConfirmation)
            {
                // A token-less dry run followed by a refused real call is the same refusal as one asked first: give the
                // surface its second dry run, and keep this refusal when that still issues no token and rerunning is off.
                var retried = await ConfirmAsync(actor, operation, input, ask, recheck, cancellationToken, afterRefusal: true, rerunAfterRefusedWithoutToken).ConfigureAwait(false);
                if (retried is null)
                {
                    throw;
                }
                return retried;
            }
        }
        var prompt = new ConfirmationPrompt(operation, dry, token, dry.ConfirmTokenExpires ?? DateTimeOffset.MaxValue);
        var question = ask(prompt);
        if (question is null)
        {
            return new ConfirmationStep.Asked(prompt);
        }
        var answer = await AskWithDeadlineAsync(question, cancellationToken).ConfigureAwait(false);
        if (answer == ConfirmationAnswer.Declined)
        {
            return new ConfirmationStep.Declined(prompt);
        }
        // The answer can take minutes: the call runs with what the person may do now.
        if (recheck is not null)
        {
            actor = await recheck(actor, cancellationToken).ConfigureAwait(false);
        }
        return new ConfirmationStep.Ran(await _run(actor, operation, input, false, token, cancellationToken).ConfigureAwait(false), FromConfirmation: true);
    }

    /// <summary>
    /// Asks the surface's question and ends it after the confirm token's lifetime: a token that stops working while the
    /// question is open must not leave the call waiting forever (the host's timer is the host's clock).
    /// </summary>
    private async Task<ConfirmationAnswer> AskWithDeadlineAsync(
        ConfirmationQuestion question,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var timer = _clock.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), deadline, OperationExecutor.ConfirmTokenLifetime, Timeout.InfiniteTimeSpan);
        try
        {
            return await question(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Fail.Unavailable(UnavailableReason.ConfirmationTimeout,
                $"The person didn't answer within {OperationExecutor.ConfirmTokenLifetime.TotalMinutes:0} minutes, so the question ended. Nothing changed.",
                "Ask again: the answer came too late, and the confirm token expired with the question.");
        }
    }

    /// <summary>
    /// The actor after waiting for a person, as stored work's actor is read again: the rights they hold now, or an
    /// <c>unauthenticated</c> problem when their connection was revoked or they were disabled meanwhile.
    /// </summary>
    public static async Task<Actor> RecheckActorAsync(IStorage storage, AccessOptions access, TimeProvider clock, Actor actor, CancellationToken cancellationToken)
    {
        await using var read = await storage.BeginReadAsync(cancellationToken).ConfigureAwait(false);
        return await RecheckActorAsync(read, access, clock, actor, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The same check in a read the caller already opened (the assistant checks its session and rights together).</summary>
    public static ValueTask<Actor> RecheckActorAsync(IStorageSession read, AccessOptions access, TimeProvider clock, Actor actor, CancellationToken cancellationToken) =>
        // Without the access lock: nothing is written here, and the executor takes it for the write.
        StoredActors.RecheckAsync(read, access, actor, clock.GetUtcNow(), cancellationToken, lockAccess: false);
}
