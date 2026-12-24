using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Aronia.AspNetCore;
using Aronia.Operations;
using Aronia.Operations.Access;
using Aronia.Operations.Changesets;
using Aronia.Problems;
using Aronia.Schema;
using Aronia.Storage;

namespace Aronia.Assistant;

/// <summary>A turn's request (docs/spec/08-agents.md#a-turn), checked.</summary>
internal sealed record TurnRequest(string Model, Guid? Changeset, JsonArray Messages, string? Message, JsonObject? Context, string? ConfirmCall, bool Apply)
{
    public const int MaxMessageLength = 20_000;
    public const int MaxContextLength = 16_000;

    public static TurnRequest Parse(JsonObject body, AssistantOptions options)
    {
        var model = Conversation.Text(body["model"]) ?? options.DefaultModel!;
        if (!options.Models.ContainsKey(model))
        {
            throw Fail.Usage(UsageReason.BadInput, $"There is no model '{model}' here.", $"Use one of {string.Join(", ", options.ModelNames)}.",
                [new ProblemError("/model", "badInput", "not a model of this host")]);
        }
        Guid? changeset = null;
        if (body["changeset"] is { } given && given.GetValueKind() != System.Text.Json.JsonValueKind.Null)
        {
            changeset = Guid.TryParse(Conversation.Text(given), out var id) ? id
                : throw Fail.Usage(UsageReason.BadInput, "'changeset' is a changeset's id.", null, [new ProblemError("/changeset", "badInput", "not a uuid")]);
        }
        var messages = body["messages"] switch
        {
            null => [],
            JsonArray array => (JsonArray)array.DeepClone(),
            _ => throw Fail.Usage(UsageReason.BadInput, "'messages' is the conversation as the host returned it.", null, [new ProblemError("/messages", "badInput", "not an array")]),
        };
        var message = body["message"] is null ? null : Conversation.Text(body["message"])
            ?? throw Fail.Usage(UsageReason.BadInput, "'message' is text.", null, [new ProblemError("/message", "badInput", "not a string")]);
        if (message is { Length: > MaxMessageLength })
        {
            throw Fail.Usage(UsageReason.BadInput, $"'message' is longer than {MaxMessageLength} characters.", "Ask in fewer words.", [new ProblemError("/message", "badInput", "too long")]);
        }
        if (message?.Contains('\0', StringComparison.Ordinal) == true)
        {
            throw Fail.Usage(UsageReason.BadInput, "'message' holds a NUL character, which no text has.", "Send the message without it.", [new ProblemError("/message", "badInput", "holds a NUL character")]);
        }
        var context = body["context"] switch
        {
            null => null,
            JsonObject obj when obj.ToJsonString().Length <= MaxContextLength => (JsonObject)obj.DeepClone(),
            _ => throw Fail.Usage(UsageReason.BadInput, $"'context' is an object of at most {MaxContextLength} characters.", null, [new ProblemError("/context", "badInput", "not an object, or too long")]),
        };
        string? call = null;
        var apply = false;
        if (body["confirmation"] is { } confirmation)
        {
            if (confirmation is not JsonObject answer || Conversation.Text(answer["toolCall"]) is not { Length: > 0 } toolCall || answer["apply"] is not JsonValue flag || !flag.TryGetValue(out apply))
            {
                throw Fail.Usage(UsageReason.BadInput, "'confirmation' is { toolCall, apply: true | false }.", null, [new ProblemError("/confirmation", "badInput", "bad shape")]);
            }
            call = toolCall;
        }
        return new TurnRequest(model, changeset, messages, message, context, call, apply);
    }
}

/// <summary>Where a turn's events go: the endpoint writes them as server-sent events.</summary>
internal delegate Task TurnEvents(string name, JsonObject data);

/// <summary>
/// The loop (docs/spec/08-agents.md#a-turn, ADR 0034): the model streams, its tool calls run through the executor as the
/// assistant's actor with the conversation's changeset as every write's target, a write that needs confirming ends the
/// turn with <c>confirm</c>, and the turn ends when the model answers or a limit is reached. The session, the person's
/// rights and the turn's lease are checked before every model call and tool step. However a turn ends, every tool call in
/// the conversation it returns is answered (but those of a <c>confirm</c>), so the conversation can go on. Nothing outlives
/// the request but the changeset, the usage counts and, for a while, what an answered confirmation did.
/// </summary>
internal sealed partial class AssistantTurn(
    AssistantState state, AssistantTools tools, AssistantPrompt prompt, AssistantBudget budget, PendingConfirmations confirmations,
    OperationExecutor executor, IStorage storage, SchemaRegistry schema, AccessOptions access, IAssistantUsageStore store, TimeProvider clock, ILogger<AssistantTurn> logger)
{
    private AssistantOptions Options => state.Options;

    /// <summary>The assistant's actor for the person (ADR 0035): their user and session, through its own client, an agent.</summary>
    public Actor ActorFor(Actor person) => person with
    {
        Client = Actor.AssistantClient,
        Assistant = true,
        Agent = true,
        WithholdsPersonalData = !Options.SendPersonalData,
    };

    /// <summary>Takes the person's one running turn (docs/spec/08-agents.md#one-turn-at-a-time), refused with <c>turnRunning</c> while another runs.</summary>
    public Task<AssistantTurnLease> TakeAsync(Actor actor, CancellationToken ct) => AssistantTurnLease.TakeAsync(store, Options, logger, actor.Id, ct);

    /// <summary>Checks what can be refused before the stream starts: the conversation, its size, the budget and the changeset.</summary>
    public async Task<Conversation.Pending> CheckAsync(TurnRequest request, Actor actor, CancellationToken ct)
    {
        var pending = Conversation.Check(request.Messages, request.Model);
        if (pending.Calls.Count > 0)
        {
            if (request.ConfirmCall != Conversation.Text(pending.Calls[0]["id"]) || request.Message is not null)
            {
                throw Fail.Usage(UsageReason.BadInput, "The conversation waits for the person's answer to a confirmation.",
                    "Send confirmation { toolCall, apply } for its first unanswered tool call, without message.", [new ProblemError("/confirmation", "badInput", "expected")]);
            }
            // Only the calls the host left waiting run after the answer: a history whose open calls differ isn't the host's.
            if (confirmations.Find(PendingConfirmations.Place.Of(actor.SessionId!.Value, request.Changeset, request.Messages), request.ConfirmCall!) is { } kept && !kept.Matches(pending.Calls))
            {
                throw Fail.Usage(UsageReason.BadInput, "The conversation's open tool calls aren't the ones this host left waiting for the confirmation.",
                    "Send the messages back as the host returned them.", [new ProblemError("/messages", "badInput", "open tool calls changed")]);
            }
        }
        else if (request.ConfirmCall is not null || request.Message is not { Length: > 0 })
        {
            throw Fail.Usage(UsageReason.BadInput, "Send the person's message (and no confirmation: nothing waits for one).", null, [new ProblemError("/message", "badInput", "required")]);
        }
        if (Conversation.EstimateTokens(request.Messages) > Options.MaxConversationTokens)
        {
            throw Fail.Usage(UsageReason.ConversationTooLong, $"The conversation is longer than this host's {Options.MaxConversationTokens} tokens.",
                "Start a new conversation.");
        }
        // An answer to a confirmation asks no model itself: it is taken, and the turn ends (`budget`) before the next model call.
        if (pending.Calls.Count == 0 && !await budget.HasLeftAsync(actor.Id, ct).ConfigureAwait(false))
        {
            throw Fail.RateLimited(RateLimitedReason.BudgetSpent, "You have spent today's assistant budget.", "Wait for the next day (UTC), or ask an administrator to raise it.");
        }
        var pointer = PointedElement.Parse(request.Context);
        if (request.Changeset is { } id)
        {
            // The browser's changeset (a new conversation's chosen one, M22-C, or the one its first write made) is checked
            // before any model call as a write into it would be: the person reads it, it is in a state writes take
            // (ChangesetStates.Writable, what ChangesetRules.EnsureWritable refuses on), and they may write into
            // changesets (a dry run of a no-op changesets.update runs the executor's scope and permission checks and
            // writes nothing). The core's write rules stay its own: each write is checked again when it runs.
            var changeset = await executor.ExecuteAsync(new GetChangeset { Changeset = id }, new ExecutionOptions(actor), ct).ConfigureAwait(false);
            if (!ChangesetStates.Writable.Contains(changeset.State))
            {
                throw Fail.Conflict(ConflictReason.ChangesetNotOpen, $"The changeset \"{changeset.Title}\" is {changeset.State.Replace('_', ' ')}.",
                    "Start a new conversation: its first change makes a changeset of its own.");
            }
            await executor.ExecuteAsync(new UpdateChangeset { Changeset = id }, new ExecutionOptions(actor, DryRun: true), ct).ConfigureAwait(false);
        }
        if (pointer is not null && request.Message is not null)
        {
            // The pointed element is read here, as the person's assistant: the browser sent only where.
            request.Context!["pointed"] = await PointedElement.ResolveAsync(pointer, actor, executor, schema, ct).ConfigureAwait(false);
        }
        else
        {
            request.Context?.Remove("pointed");
        }
        return pending;
    }

    /// <summary>Whether the turn's session is still live and the person's (ADR 0025): a sign-out or a revoke ends the turn.</summary>
    public async Task<bool> SessionLiveAsync(Actor actor, CancellationToken ct)
    {
        if (actor.SessionId is not { } id)
        {
            return false;
        }
        await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        return await SessionLiveAsync(read, id, actor, ct).ConfigureAwait(false);
    }

    private async Task<bool> SessionLiveAsync(IStorageSession read, Guid id, Actor actor, CancellationToken ct)
    {
        var session = await read.Identity.GetSessionAsync(id, ct).ConfigureAwait(false);
        if (session is null || session.UserId != actor.Id || session.RevokedAt is not null || session.ExpiresAt <= clock.GetUtcNow())
        {
            return false;
        }
        return await read.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false) is not { DisabledAt: not null };
    }

    /// <summary>
    /// Before every model call and tool step: the turn is still the person's running one, their session is live, and the
    /// actor holds what they may do now (read again as stored work's actor is, <see cref="StoredActors.RecheckAsync"/>: a
    /// removed role, a narrowed grant or a disabled user counts from the next step). A stop reason when the turn ends here.
    /// </summary>
    private async Task<string?> StepAsync(Run run, CancellationToken ct)
    {
        if (!await run.Lease.HoldAsync(ct).ConfigureAwait(false))
        {
            // The database was out of reach for longer than the lease, and the person started another turn meanwhile.
            run.Ending = "Another turn took over, so this call didn't run.";
            run.Problem = new JsonObject { ["reason"] = "turnRunning", ["message"] = "The assistant started another answer to you, so this one ended." };
            return "failed";
        }
        run.Ending = "The person's session ended, so this call didn't run.";
        if (run.Actor.SessionId is not { } id)
        {
            return "sessionEnded";
        }
        await using var read = await storage.BeginReadAsync(ct).ConfigureAwait(false);
        if (!await SessionLiveAsync(read, id, run.Actor, ct).ConfigureAwait(false))
        {
            return "sessionEnded";
        }
        try
        {
            // Without the access lock: nothing is written here, and the executor takes it for each write.
            run.Actor = await StoredActors.RecheckAsync(read, access, run.Actor, clock.GetUtcNow(), ct, lockAccess: false).ConfigureAwait(false);
        }
        catch (ProblemException ex) when (ex.Problem.Code == ProblemCode.Unauthenticated)
        {
            return "sessionEnded";
        }
        if (!run.Actor.HasPermission(Permissions.AssistantUse))
        {
            run.Ending = "The person may not use the assistant any more, so this call didn't run.";
            run.Problem = new JsonObject
            {
                ["reason"] = "missingPermission",
                ["message"] = "You may not use the assistant any more. What it changed is in the changeset; ask an administrator if you should have access.",
            };
            return "notPermitted";
        }
        return null;
    }

    private sealed class Run(TurnRequest request, Actor actor, AssistantTurnLease lease, TurnEvents emit)
    {
        public TurnRequest Request { get; } = request;

        /// <summary>The person's assistant with the rights read at the last step.</summary>
        public Actor Actor { get; set; } = actor;

        public AssistantTurnLease Lease { get; } = lease;

        /// <summary>The call running now: when the turn breaks off under it, its outcome is unknown.</summary>
        public string? Running { get; set; }

        /// <summary>Whether the model is being asked: a failure then is the provider's.</summary>
        public bool Asking { get; set; }

        /// <summary>The confirmation the person answers, with what became of it and the calls after it so far.</summary>
        public PendingConfirmations.Entry? Kept { get; set; }

        /// <summary>Why the calls left don't run, when a step check ended the turn.</summary>
        public string Ending { get; set; } = "";

        /// <summary>What <c>done</c> says went wrong.</summary>
        public JsonObject? Problem { get; set; }

        public TurnEvents Emit { get; } = emit;

        public JsonArray Messages { get; } = request.Messages;

        public Guid? Changeset { get; set; } = request.Changeset;

        public int Steps { get; set; }

        public bool Counted { get; set; }

        /// <summary>The changeset this turn made, if it did.</summary>
        public (Guid Id, string Title)? Made { get; set; }

        /// <summary>The tool message being filled: the conversation's last message when it answers the last assistant message's calls.</summary>
        public JsonArray Results()
        {
            if (Messages[^1] is JsonObject last && Conversation.Text(last["role"]) == Conversation.Tool)
            {
                return last["content"]!.AsArray();
            }
            var content = new JsonArray();
            Messages.Add((JsonNode)new JsonObject { ["role"] = Conversation.Tool, ["content"] = content });
            return content;
        }
    }

    /// <summary>Runs the turn to its end, emitting its events; the last is <c>done</c>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Once the stream started, a failure ends the turn with done.")]
    public async Task RunAsync(TurnRequest request, Actor actor, Conversation.Pending pending, AssistantTurnLease lease, TurnEvents emit, CancellationToken ct)
    {
        var run = new Run(request, actor, lease, emit);
        string stop;
        try
        {
            stop = await LoopAsync(run, pending, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stop = "cancelled";
        }
        catch (Exception ex) when (run.Asking && ex is (ModelProviderException or HttpRequestException or TaskCanceledException))
        {
            // The provider failed or timed out: what was done so far stays, and the conversation can go on. What it said
            // goes to the host's log only (it may name the account or echo the request); the person gets its kind.
            LogProviderFailed(logger, ex.Message);
            stop = "failed";
            run.Problem = new JsonObject
            {
                ["message"] = ex switch
                {
                    TaskCanceledException => "The model didn't answer in time.",
                    HttpRequestException => "The host couldn't reach the model's provider.",
                    ModelProviderException { Kind: ModelProviderFailure.Auth } => "The model's provider refused the host's key. An administrator needs to check it.",
                    ModelProviderException { Kind: ModelProviderFailure.RateLimit } => "The model's provider is limiting this host's requests. Try again in a minute.",
                    ModelProviderException { Kind: ModelProviderFailure.Overloaded } => "The model's provider is busy or not answering. Try again in a moment.",
                    ModelProviderException { Kind: ModelProviderFailure.TooSlow } => "The model took too long to finish its answer.",
                    _ => "The model's provider failed to answer. The details are in the host's log.",
                },
            };
        }
        catch (Exception ex)
        {
            LogFailed(logger, ex);
            stop = "failed";
            run.Problem = new JsonObject { ["message"] = "The turn failed unexpectedly. It has been logged." };
        }
        if (stop == "cancelled")
        {
            return;
        }
        if (stop == "failed")
        {
            AnswerOpen(run);
        }
        await emit("messages", new JsonObject { ["messages"] = run.Messages.DeepClone(), ["changeset"] = run.Changeset?.ToString() }).ConfigureAwait(false);
        var done = new JsonObject { ["stop"] = stop };
        if (run.Problem is { } problem)
        {
            done["problem"] = problem;
        }
        await emit("done", done).ConfigureAwait(false);
    }

    private async Task<string> LoopAsync(Run run, Conversation.Pending pending, CancellationToken ct)
    {
        if (pending.Calls.Count > 0)
        {
            // Found first: however the turn ends, an answer sent again is told what the first one did.
            run.Kept = confirmations.Find(PendingConfirmations.Place.Of(run.Actor.SessionId!.Value, run.Changeset, run.Messages), Conversation.Text(pending.Calls[0]["id"])!);
            if (run.Kept?.Done.Made is { } made && run.Changeset is null)
            {
                run.Changeset = made.Id;
                run.Made = made;
                await run.Emit("changeset", new JsonObject { ["id"] = made.Id.ToString(), ["title"] = made.Title }).ConfigureAwait(false);
            }
            if (await StepAsync(run, ct).ConfigureAwait(false) is { } over)
            {
                return Ended(run, pending.Calls, over);
            }
            if (await AnswerConfirmationAsync(run, pending.Calls, ct).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }
        else
        {
            var content = new JsonArray();
            if (run.Request.Context is { Count: > 0 } context)
            {
                // A value in it (what was pointed at) is somebody's content: without a "<" of its own it can't end the block.
                var json = context.ToJsonString(Conversation.ModelJson).Replace("<", "\\u003c", StringComparison.Ordinal);
                content.Add((JsonNode)Conversation.TextBlock("<context>\n" + json + "\n</context>"));
            }
            content.Add((JsonNode)Conversation.TextBlock(run.Request.Message!));
            if (run.Messages.Count > 0 && run.Messages[^1] is JsonObject last && Conversation.Text(last["role"]) == Conversation.User)
            {
                // The last turn ended before the model answered (it failed, the session ended, the budget ran out): this
                // message joins that one, so the conversation still alternates and goes on.
                foreach (var block in content.ToList())
                {
                    content.Remove(block);
                    last["content"]!.AsArray().Add(block);
                }
            }
            else
            {
                run.Messages.Add((JsonNode)new JsonObject { ["role"] = Conversation.User, ["content"] = content });
            }
        }
        var client = state.Client(run.Request.Model);
        var model = Options.Models[run.Request.Model];
        while (true)
        {
            if (await StepAsync(run, ct).ConfigureAwait(false) is { } over)
            {
                return over;
            }
            if (!await budget.HasLeftAsync(run.Actor.Id, ct).ConfigureAwait(false))
            {
                return "budget";
            }
            var options = new ChatOptions
            {
                ModelId = state.ModelId(run.Request.Model),
                MaxOutputTokens = model.MaxOutputTokens,
                Tools = [.. tools.Declarations],
                AdditionalProperties = new() { [AssistantChatOptions.Person] = PersonKey(run.Actor.Id) },
            };
            List<ChatMessage> messages = [prompt.Message, .. Conversation.ToChat(run.Messages)];
            List<AIContent> answer = [];
            var usage = new UsageDetails();
            ChatFinishReason? finish = null;
            // What the model wrote (characters), for the estimate when the provider reports no usage, and whether it began.
            var written = new Written();
            var begun = false;
            var ended = false;
            AssistantTokens tokens;
            bool estimated;
            run.Asking = true;
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(messages, options, ct).ConfigureAwait(false))
                {
                    begun = true;
                    finish = update.FinishReason ?? finish;
                    written.Add(update);
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case UsageContent counts:
                                usage.Add(counts.Details);
                                break;
                            case TextContent text:
                                if (text.Text.Length > 0)
                                {
                                    await run.Emit("text", new JsonObject { ["text"] = text.Text }).ConfigureAwait(false);
                                    answer.Add(text);
                                }
                                break;
                            default:
                                answer.Add(content);
                                break;
                        }
                    }
                }
                ended = true;
            }
            finally
            {
                // Charged whatever ends the call (the person stopping, a failure, a stall): what the provider reported so far,
                // or, when it reported nothing, an estimate. A call the provider refused, or that never reached it, is free.
                tokens = Tokens(usage);
                estimated = tokens == default && (begun || ct.IsCancellationRequested);
                if (estimated)
                {
                    tokens = Estimate(run.Messages, written.Characters);
                }
                else if (!ended && OutputTokens(written.Characters) is var arrived && arrived > tokens.Output)
                {
                    // Broken off before its output was reported (Anthropic reports the input first): what arrived counts.
                    tokens = tokens with { Output = arrived };
                }
                await budget.RecordAsync(run.Actor.Id, run.Request.Model, tokens, turn: !run.Counted, CancellationToken.None).ConfigureAwait(false);
                run.Counted = true;
            }
            run.Asking = false;
            var counted = new JsonObject
            {
                ["input"] = tokens.Input, ["cacheWrite"] = tokens.CacheWrite, ["cacheRead"] = tokens.CacheRead, ["output"] = tokens.Output,
            };
            if (estimated)
            {
                counted["estimated"] = true;
            }
            await run.Emit("usage", counted).ConfigureAwait(false);
            var said = Conversation.FromAnswer(answer, run.Request.Model);
            if (said is null)
            {
                return finish == ChatFinishReason.Length ? "outputLimit" : "answered";
            }
            run.Messages.Add((JsonNode)said);
            var calls = said["content"]!.AsArray().OfType<JsonObject>().Where(b => Conversation.Text(b["type"]) == "toolCall").ToList();
            if (calls.Count == 0)
            {
                return finish == ChatFinishReason.Length ? "outputLimit" : "answered";
            }
            if (await RunCallsAsync(run, calls, ct).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }
    }

    /// <summary>
    /// Runs tool calls in order; a stop reason when the turn ends among them, else null. After a confirmation,
    /// <paramref name="done"/> keeps what each write came to, and a call it knows is answered from it, not run again.
    /// </summary>
    private async Task<string?> RunCallsAsync(Run run, IReadOnlyList<JsonObject> calls, CancellationToken ct, PendingConfirmations.Done? done = null)
    {
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            var id = Conversation.Text(call["id"])!;
            if (done?.Outcomes.TryGetValue(id, out var known) == true)
            {
                await AnswerAsync(run, id, Conversation.Text(call["name"])!, known).ConfigureAwait(false);
                continue;
            }
            if (run.Steps >= Options.MaxStepsPerTurn)
            {
                foreach (var left in calls.Skip(i))
                {
                    run.Results().Add((JsonNode)Conversation.ResultBlock(Conversation.Text(left["id"])!,
                        $"{{\"notRun\":true,\"message\":\"The turn reached its limit of {Options.MaxStepsPerTurn} tool calls, so this call didn't run. Tell the person what you did and what is left; they can ask you to go on.\"}}"));
                }
                return "steps";
            }
            if (await StepAsync(run, ct).ConfigureAwait(false) is { } over)
            {
                return Ended(run, calls.Skip(i), over);
            }
            run.Steps++;
            var name = Conversation.Text(call["name"])!;
            var input = call["input"]!.AsObject();
            await run.Emit("tool", new JsonObject { ["toolCall"] = id, ["tool"] = name, ["input"] = input.DeepClone() }).ConfigureAwait(false);
            ToolOutcome outcome;
            if (Conversation.Text(call[Conversation.InputError]) is { } bad)
            {
                await AnswerAsync(run, id, name, new ToolOutcome.Refused(new JsonObject
                {
                    ["error"] = new JsonObject
                    {
                        ["code"] = "usage", ["reason"] = "badInput",
                        ["message"] = "This call's input wasn't valid JSON, so it didn't run. Call the tool again with a JSON object. " + bad,
                    },
                }.ToJsonString(Conversation.ModelJson), "badInput")).ConfigureAwait(false);
                continue;
            }
            if (tools.Writes(name) && run.Changeset is null && name == "request_review")
            {
                outcome = new ToolOutcome.Refused("{\"error\":{\"code\":\"usage\",\"reason\":\"nothingToReview\",\"message\":\"This conversation hasn't changed anything yet, so there is nothing to review.\"}}", "nothingToReview");
            }
            else
            {
                run.Running = id;
                if (tools.WritesToChangeset(name) && run.Changeset is null)
                {
                    if (await CreateChangesetAsync(run, ct).ConfigureAwait(false) is { } refused)
                    {
                        await AnswerAsync(run, id, name, refused).ConfigureAwait(false);
                        continue;
                    }
                    if (done is not null)
                    {
                        done.Made = run.Made;
                    }
                }
                if (done is not null && tools.Writes(name))
                {
                    done.Outcomes[id] = new ToolOutcome.Unknown();
                }
                outcome = await tools.RunAsync(run.Actor, name, input, run.Changeset, ct).ConfigureAwait(false);
                if (done is not null && tools.Writes(name))
                {
                    if (outcome is ToolOutcome.Confirm)
                    {
                        done.Outcomes.TryRemove(id, out _);
                    }
                    else
                    {
                        done.Outcomes[id] = outcome;
                    }
                }
            }
            if (outcome is ToolOutcome.Confirm confirm)
            {
                run.Running = null;
                confirmations.Keep(PendingConfirmations.Place.Of(run.Actor.SessionId!.Value, run.Changeset, run.Messages), id,
                    new PendingConfirmations.Entry(confirm.Operation, confirm.Input, confirm.Token, confirm.Expires,
                        (JsonObject)call.DeepClone(), [.. calls.Skip(i + 1).Select(c => (JsonObject)c.DeepClone())], done ?? new PendingConfirmations.Done()));
                await run.Emit("tool", new JsonObject { ["toolCall"] = id, ["tool"] = name, ["outcome"] = "confirm" }).ConfigureAwait(false);
                await run.Emit("confirm", new JsonObject { ["toolCall"] = id, ["tool"] = name, ["input"] = input.DeepClone(), ["dryRun"] = confirm.DryRun }).ConfigureAwait(false);
                return "confirm";
            }
            await AnswerAsync(run, id, name, outcome).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>
    /// The person's answer to the confirmation the last turn ended with, as the pending call's result, then the calls made
    /// after it. An answer sent again (its response was lost) gets what the first one did: the write runs once.
    /// </summary>
    private async Task<string?> AnswerConfirmationAsync(Run run, IReadOnlyList<JsonObject> calls, CancellationToken ct)
    {
        var id = Conversation.Text(calls[0]["id"])!;
        var name = Conversation.Text(calls[0]["name"])!;
        var kept = run.Kept;
        var live = kept is not null && confirmations.Live(kept);
        ToolOutcome outcome;
        if (kept?.Done.Outcomes.TryGetValue(id, out var known) == true && !(known is ToolOutcome.Unknown && run.Request.Apply && live))
        {
            // Answered before: what that did stands, whatever this answer says.
            outcome = known;
        }
        else if (!run.Request.Apply)
        {
            outcome = new ToolOutcome.Refused("{\"declined\":true,\"message\":\"The person declined, so nothing changed. Don't try it again unless they ask.\"}", "declined");
        }
        else if (kept is null)
        {
            outcome = new ToolOutcome.Refused("{\"expired\":true,\"message\":\"The host doesn't have this confirmation any more (it expired, or the host restarted), so this answer changed nothing. "
                + "An earlier answer to it may have: check whether the change is there before asking to try again.\"}", "expired");
        }
        else if (!live)
        {
            outcome = new ToolOutcome.Refused("{\"expired\":true,\"message\":\"The confirmation expired before the person answered, so nothing changed. Ask whether to try again.\"}", "expired");
        }
        else
        {
            // Stopped before it ran: the confirmation stays, so the answer can be sent again. Once it runs, it runs to its
            // end whether or not the browser waits, and what it did is kept. (With an outcome nobody saw, the same token
            // answers with the first call's result, or makes the change that wasn't.)
            ct.ThrowIfCancellationRequested();
            run.Steps++;
            run.Running = id;
            kept.Done.Outcomes[id] = new ToolOutcome.Unknown();
            outcome = await tools.ConfirmAsync(run.Actor, name, kept.Operation, kept.Input, run.Changeset, kept.Token, CancellationToken.None).ConfigureAwait(false);
            kept.Done.Outcomes[id] = outcome;
        }
        await AnswerAsync(run, id, name, outcome).ConfigureAwait(false);
        if (live)
        {
            return await RunCallsAsync(run, [.. calls.Skip(1)], ct, kept!.Done).ConfigureAwait(false);
        }
        // Without the host's live record of them (expired, or another replica), the calls after it aren't run.
        foreach (var call in calls.Skip(1))
        {
            if (kept?.Done.Outcomes.TryGetValue(Conversation.Text(call["id"])!, out var done) == true)
            {
                await AnswerAsync(run, Conversation.Text(call["id"])!, Conversation.Text(call["name"])!, done).ConfigureAwait(false);
            }
            else
            {
                NotRun(run, [call], "The confirmation before this call expired, so it didn't run.");
            }
        }
        return null;
    }

    private async Task AnswerAsync(Run run, string id, string name, ToolOutcome outcome)
    {
        run.Results().Add((JsonNode)Conversation.ResultBlock(id, Cut(outcome.Content)));
        run.Running = null;
        var done = new JsonObject { ["toolCall"] = id, ["tool"] = name, ["outcome"] = outcome is ToolOutcome.Done ? "ok" : "refused" };
        if (outcome is ToolOutcome.Refused refused)
        {
            done["reason"] = refused.Reason;
        }
        else if (outcome is ToolOutcome.Unknown)
        {
            done["reason"] = "outcomeUnknown";
        }
        await run.Emit("tool", done).ConfigureAwait(false);
        if (outcome is ToolOutcome.Done { Data: var data } && tools.Writes(name) && data["entry"] is JsonObject entry)
        {
            await run.Emit("wrote", new JsonObject
            {
                ["entry"] = entry["id"]?.DeepClone(), ["locale"] = entry["locale"]?.DeepClone(), ["changeset"] = run.Changeset?.ToString(),
            }).ConfigureAwait(false);
        }
    }

    /// <summary>A result over <see cref="AssistantOptions.MaxToolResultTokens"/>, cut with a note saying so.</summary>
    private string Cut(string content)
    {
        var max = Options.MaxToolResultTokens * 4;
        return content.Length <= max ? content
            : AgentTools.Cut(content, max) + $"\n[Cut: the result was about {content.Length / 4} tokens, over the limit of {Options.MaxToolResultTokens}. Read less: use select, a smaller page or a narrower query.]";
    }

    /// <summary>Answers calls the turn won't run because a step check ended it (<see cref="Run.Ending"/> says why).</summary>
    private string Ended(Run run, IEnumerable<JsonObject> calls, string stop)
    {
        NotRun(run, calls, run.Ending);
        return stop;
    }

    /// <summary>
    /// After a failure, answers the calls the conversation leaves open: the one that was running may have done its work, the
    /// others didn't run. Without this every later message would be refused, since a call waits for its answer.
    /// </summary>
    private void AnswerOpen(Run run)
    {
        var last = run.Messages.Count - 1;
        while (last >= 0 && Conversation.Text(run.Messages[last]?["role"]) == Conversation.Tool)
        {
            last--;
        }
        if (last < 0 || Conversation.Text(run.Messages[last]?["role"]) != Conversation.Assistant)
        {
            return;
        }
        var calls = run.Messages[last]!["content"]!.AsArray().OfType<JsonObject>().Where(b => Conversation.Text(b["type"]) == "toolCall").ToList();
        var answered = last + 1 < run.Messages.Count ? run.Messages[last + 1]!["content"]!.AsArray().Count : 0;
        foreach (var call in calls.Skip(answered))
        {
            if (Conversation.Text(call["id"]) is { } id && id == run.Running)
            {
                run.Results().Add((JsonNode)Conversation.ResultBlock(id, new ToolOutcome.Unknown().Content));
            }
            else
            {
                NotRun(run, [call], "The turn failed before this call, so it didn't run.");
            }
        }
    }

    private void NotRun(Run run, IEnumerable<JsonObject> calls, string why)
    {
        foreach (var call in calls)
        {
            var id = Conversation.Text(call["id"])!;
            // An earlier answer to the same confirmation may have run it: what it did then stands.
            run.Results().Add((JsonNode)Conversation.ResultBlock(id, run.Kept?.Done.Outcomes.TryGetValue(id, out var known) == true
                ? Cut(known.Content)
                : new JsonObject { ["notRun"] = true, ["message"] = why }.ToJsonString(Conversation.ModelJson)));
        }
    }

    /// <summary>The longest changeset description taken from the person's request.</summary>
    private const int MaxDescription = 500;

    /// <summary>The conversation's changeset, made on its first write: <c>named</c>, the person's, titled from their request.</summary>
    private async Task<ToolOutcome?> CreateChangesetAsync(Run run, CancellationToken ct)
    {
        // The first request comes back from the browser: a NUL in it (TurnRequest refuses one in a message) is no text to store.
        var request = (FirstRequest(run.Messages) ?? run.Request.Message ?? "").Replace("\0", "", StringComparison.Ordinal);
        try
        {
            var created = await executor.ExecuteAsync(new CreateChangeset
            {
                Title = Title(request),
                Description = request.Length > MaxDescription ? AgentTools.Cut(request, MaxDescription) + "…" : request,
            }, new ExecutionOptions(run.Actor), ct).ConfigureAwait(false);
            run.Changeset = created.Id;
            run.Made = (created.Id, created.Title);
            await run.Emit("changeset", new JsonObject { ["id"] = created.Id.ToString(), ["title"] = created.Title }).ConfigureAwait(false);
            return null;
        }
        catch (ProblemException ex)
        {
            return new ToolOutcome.Refused(new JsonObject
            {
                ["error"] = new JsonObject { ["code"] = ex.Problem.Code.WireName(), ["reason"] = ex.Problem.Reason, ["message"] = ex.Problem.Detail ?? ex.Problem.Title },
            }.ToJsonString(Conversation.ModelJson), ex.Problem.Reason ?? ex.Problem.Code.WireName());
        }
    }

    /// <summary>The person's first request in the conversation: the first user message's last text block.</summary>
    private static string? FirstRequest(JsonArray messages) =>
        messages.OfType<JsonObject>().FirstOrDefault(m => Conversation.Text(m["role"]) == Conversation.User)?["content"]?.AsArray().LastOrDefault() is JsonObject block
            ? Conversation.Text(block["text"]) : null;

    /// <summary>"Assistant: " and the request's first words, at most about 60 characters.</summary>
    internal static string Title(string request)
    {
        var words = request.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var title = new StringBuilder();
        foreach (var word in words)
        {
            if (title.Length + word.Length + 1 > 60)
            {
                title.Append('…');
                break;
            }
            title.Append(title.Length == 0 ? "" : " ").Append(word);
        }
        return "Assistant: " + (title.Length == 0 ? "changes" : title.ToString());
    }

    private static AssistantTokens Tokens(UsageDetails usage)
    {
        // A count below none is none, whatever client reported it: a call never gives budget back.
        var input = Math.Max(0, usage.InputTokenCount ?? 0);
        var read = Math.Max(0, usage.CachedInputTokenCount ?? 0);
        var write = Math.Max(0, usage.AdditionalCounts?.TryGetValue(Conversation.CacheWriteCount, out var w) == true ? w : 0);
        return new AssistantTokens(Math.Max(0, input - read - write), write, read, Math.Max(0, usage.OutputTokenCount ?? 0));
    }

    /// <summary>
    /// What a call is charged when its provider reported nothing (docs/spec/08-agents.md#limits-and-cost): everything sent
    /// (the system text, the tools, the conversation) as uncached input and everything that arrived as output, at four
    /// characters a token. It errs on the high side, since a cached prefix can't be known.
    /// </summary>
    private AssistantTokens Estimate(JsonArray messages, long written) => new(
        (prompt.Length + tools.DeclarationsLength) / Conversation.CharactersPerToken + Conversation.EstimateTokens(messages), 0, 0,
        OutputTokens(written));

    private static long OutputTokens(long written) => (written + Conversation.CharactersPerToken - 1) / Conversation.CharactersPerToken;

    /// <summary>Counts what a model wrote as it arrives: text, and tool inputs and reasoning by their pieces or, when a client doesn't report those, whole.</summary>
    private sealed class Written
    {
        private long _text, _pieces, _whole;

        public long Characters => _text + Math.Max(_pieces, _whole);

        public void Add(ChatResponseUpdate update)
        {
            if (update.AdditionalProperties?.TryGetValue(AssistantChatOptions.OutputCharacters, out var pieces) == true && pieces is long more)
            {
                _pieces += more;
            }
            foreach (var content in update.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        _text += text.Text?.Length ?? 0;
                        break;
                    case TextReasoningContent reasoning:
                        _whole += reasoning.Text?.Length ?? 0;
                        break;
                    case FunctionCallContent call:
                        _whole += (call.Name?.Length ?? 0) + Conversation.Input(call.Arguments).ToJsonString(Conversation.ModelJson).Length;
                        break;
                }
            }
        }
    }

    /// <summary>An opaque key for the person (no id leaves the host): a hash of their user id.</summary>
    private static string PersonKey(string userId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("aronia-assistant:" + userId)))[..16];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The assistant's model provider failed: {Detail}")]
    private static partial void LogProviderFailed(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "An assistant turn failed unexpectedly.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
