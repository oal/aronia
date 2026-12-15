using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Aronia.Operations;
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
/// turn with <c>confirm</c>, and the turn ends when the model answers or a limit is reached. The session is checked before
/// every model call and tool step. Nothing outlives the request but the changeset and the usage counts.
/// </summary>
internal sealed partial class AssistantTurn(
    AssistantState state, AssistantTools tools, AssistantPrompt prompt, AssistantBudget budget, PendingConfirmations confirmations,
    OperationExecutor executor, IStorage storage, SchemaRegistry schema, TimeProvider clock, ILogger<AssistantTurn> logger)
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
            if (confirmations.Peek(actor.SessionId!.Value, request.ConfirmCall!) is { } kept && !kept.Matches(pending.Calls))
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
        if (!await budget.HasLeftAsync(actor.Id, ct).ConfigureAwait(false))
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
        var session = await read.Identity.GetSessionAsync(id, ct).ConfigureAwait(false);
        if (session is null || session.UserId != actor.Id || session.RevokedAt is not null || session.ExpiresAt <= clock.GetUtcNow())
        {
            return false;
        }
        return await read.Identity.GetUserAsync(actor.Id, ct).ConfigureAwait(false) is not { DisabledAt: not null };
    }

    private sealed class Run(TurnRequest request, Actor actor, TurnEvents emit)
    {
        public TurnRequest Request { get; } = request;

        public Actor Actor { get; } = actor;

        public TurnEvents Emit { get; } = emit;

        public JsonArray Messages { get; } = request.Messages;

        public Guid? Changeset { get; set; } = request.Changeset;

        public int Steps { get; set; }

        public bool Counted { get; set; }

        /// <summary>The tool message being filled: the conversation's last message when it answers the last assistant message's calls.</summary>
        public JsonArray Results()
        {
            if (Messages[^1] is JsonObject last && Conversation.Text(last["role"]) == Conversation.Tool)
            {
                return last["content"]!.AsArray();
            }
            var content = new JsonArray();
            Messages.Add(new JsonObject { ["role"] = Conversation.Tool, ["content"] = content });
            return content;
        }
    }

    /// <summary>Runs the turn to its end, emitting its events; the last is <c>done</c>.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Once the stream started, a failure ends the turn with done.")]
    public async Task RunAsync(TurnRequest request, Actor actor, Conversation.Pending pending, TurnEvents emit, CancellationToken ct)
    {
        var run = new Run(request, actor, emit);
        string stop;
        JsonObject? failure = null;
        try
        {
            stop = await LoopAsync(run, pending, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stop = "cancelled";
        }
        catch (Exception ex) when (ex is ModelProviderException or HttpRequestException or TaskCanceledException)
        {
            // The provider failed or timed out: what was done so far stays, and the conversation can go on. What it said
            // goes to the host's log only (it may name the account or echo the request); the person gets its kind.
            LogProviderFailed(logger, ex.Message);
            stop = "failed";
            failure = new JsonObject
            {
                ["message"] = ex switch
                {
                    TaskCanceledException => "The model didn't answer in time.",
                    HttpRequestException => "The host couldn't reach the model's provider.",
                    ModelProviderException { Kind: ModelProviderFailure.Auth } => "The model's provider refused the host's key. An administrator needs to check it.",
                    ModelProviderException { Kind: ModelProviderFailure.RateLimit } => "The model's provider is limiting this host's requests. Try again in a minute.",
                    ModelProviderException { Kind: ModelProviderFailure.Overloaded } => "The model's provider is busy or not answering. Try again in a moment.",
                    _ => "The model's provider failed to answer. The details are in the host's log.",
                },
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(logger, ex);
            stop = "failed";
            failure = new JsonObject { ["message"] = "The turn failed unexpectedly. It has been logged." };
        }
        if (stop == "cancelled")
        {
            return;
        }
        await emit("messages", new JsonObject { ["messages"] = run.Messages.DeepClone(), ["changeset"] = run.Changeset?.ToString() }).ConfigureAwait(false);
        var done = new JsonObject { ["stop"] = stop };
        if (failure is not null)
        {
            done["problem"] = failure;
        }
        await emit("done", done).ConfigureAwait(false);
    }

    private async Task<string> LoopAsync(Run run, Conversation.Pending pending, CancellationToken ct)
    {
        if (pending.Calls.Count > 0)
        {
            if (!await SessionLiveAsync(run.Actor, ct).ConfigureAwait(false))
            {
                return Ended(run, pending.Calls);
            }
            var kept = confirmations.Take(run.Actor.SessionId!.Value, Conversation.Text(pending.Calls[0]["id"])!);
            await AnswerConfirmationAsync(run, pending.Calls[0], kept, ct).ConfigureAwait(false);
            var rest = pending.Calls.Skip(1).ToList();
            if (kept is null)
            {
                // Without the host's record of them (expired, or another replica), the calls after it aren't run.
                NotRun(run, rest, "The confirmation before this call expired, so it didn't run.");
            }
            else if (await RunCallsAsync(run, rest, ct).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }
        else
        {
            var content = new JsonArray();
            if (run.Request.Context is { Count: > 0 } context)
            {
                content.Add(Conversation.TextBlock("<context>\n" + context.ToJsonString(PointedElement.ModelJson) + "\n</context>"));
            }
            content.Add(Conversation.TextBlock(run.Request.Message!));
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
                run.Messages.Add(new JsonObject { ["role"] = Conversation.User, ["content"] = content });
            }
        }
        var client = state.Client(run.Request.Model);
        var model = Options.Models[run.Request.Model];
        while (true)
        {
            if (!await SessionLiveAsync(run.Actor, ct).ConfigureAwait(false))
            {
                return "sessionEnded";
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
            try
            {
                await foreach (var update in client.GetStreamingResponseAsync(messages, options, ct).ConfigureAwait(false))
                {
                    finish = update.FinishReason ?? finish;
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
            }
            finally
            {
                // Charged whatever ends the call (the person stopping, a failure, a stall): what the provider reported so far.
                await budget.RecordAsync(run.Actor.Id, run.Request.Model, Tokens(usage), turn: !run.Counted, CancellationToken.None).ConfigureAwait(false);
                run.Counted = true;
            }
            var tokens = Tokens(usage);
            await run.Emit("usage", new JsonObject
            {
                ["input"] = tokens.Input, ["cacheWrite"] = tokens.CacheWrite, ["cacheRead"] = tokens.CacheRead, ["output"] = tokens.Output,
            }).ConfigureAwait(false);
            var said = Conversation.FromAnswer(answer, run.Request.Model);
            if (said is null)
            {
                return finish == ChatFinishReason.Length ? "outputLimit" : "answered";
            }
            run.Messages.Add(said);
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

    /// <summary>Runs tool calls in order; a stop reason when the turn ends among them, else null.</summary>
    private async Task<string?> RunCallsAsync(Run run, IReadOnlyList<JsonObject> calls, CancellationToken ct)
    {
        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            var id = Conversation.Text(call["id"])!;
            if (run.Steps >= Options.MaxStepsPerTurn)
            {
                foreach (var left in calls.Skip(i))
                {
                    run.Results().Add(Conversation.ResultBlock(Conversation.Text(left["id"])!,
                        $"{{\"notRun\":true,\"message\":\"The turn reached its limit of {Options.MaxStepsPerTurn} tool calls, so this call didn't run. Tell the person what you did and what is left; they can ask you to go on.\"}}"));
                }
                return "steps";
            }
            if (!await SessionLiveAsync(run.Actor, ct).ConfigureAwait(false))
            {
                return Ended(run, calls.Skip(i));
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
                }.ToJsonString(), "badInput")).ConfigureAwait(false);
                continue;
            }
            if (tools.Writes(name) && run.Changeset is null && name == "request_review")
            {
                outcome = new ToolOutcome.Refused("{\"error\":{\"code\":\"usage\",\"reason\":\"nothingToReview\",\"message\":\"This conversation hasn't changed anything yet, so there is nothing to review.\"}}", "nothingToReview");
            }
            else
            {
                if (tools.Writes(name) && run.Changeset is null)
                {
                    if (await CreateChangesetAsync(run, ct).ConfigureAwait(false) is { } refused)
                    {
                        await AnswerAsync(run, id, name, refused).ConfigureAwait(false);
                        continue;
                    }
                }
                outcome = await tools.RunAsync(run.Actor, name, input, run.Changeset, ct).ConfigureAwait(false);
            }
            if (outcome is ToolOutcome.Confirm confirm)
            {
                confirmations.Keep(run.Actor.SessionId!.Value, id, new PendingConfirmations.Entry(confirm.Operation, confirm.Input, confirm.Token, confirm.Expires,
                    (JsonObject)call.DeepClone(), [.. calls.Skip(i + 1).Select(c => (JsonObject)c.DeepClone())]));
                await run.Emit("tool", new JsonObject { ["toolCall"] = id, ["tool"] = name, ["outcome"] = "confirm" }).ConfigureAwait(false);
                await run.Emit("confirm", new JsonObject { ["toolCall"] = id, ["tool"] = name, ["input"] = input.DeepClone(), ["dryRun"] = confirm.DryRun }).ConfigureAwait(false);
                return "confirm";
            }
            await AnswerAsync(run, id, name, outcome).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>The person's answer to the confirmation the last turn ended with, as the pending call's result.</summary>
    private async Task AnswerConfirmationAsync(Run run, JsonObject call, PendingConfirmations.Entry? kept, CancellationToken ct)
    {
        var id = Conversation.Text(call["id"])!;
        var name = Conversation.Text(call["name"])!;
        ToolOutcome outcome;
        if (!run.Request.Apply)
        {
            outcome = new ToolOutcome.Refused("{\"declined\":true,\"message\":\"The person declined, so nothing changed. Don't try it again unless they ask.\"}", "declined");
        }
        else if (kept is null)
        {
            outcome = new ToolOutcome.Refused("{\"expired\":true,\"message\":\"The confirmation expired before the person answered, so nothing changed. Ask whether to try again.\"}", "expired");
        }
        else
        {
            if (ct.IsCancellationRequested)
            {
                // Stopped before the call ran: the confirmation goes back, so the person's answer can be sent again.
                confirmations.Keep(run.Actor.SessionId!.Value, id, kept);
                ct.ThrowIfCancellationRequested();
            }
            run.Steps++;
            outcome = await tools.ConfirmAsync(run.Actor, name, kept.Operation, kept.Input, kept.Token, ct).ConfigureAwait(false);
        }
        await AnswerAsync(run, id, name, outcome).ConfigureAwait(false);
    }

    private async Task AnswerAsync(Run run, string id, string name, ToolOutcome outcome)
    {
        run.Results().Add(Conversation.ResultBlock(id, Cut(outcome.Content)));
        var done = new JsonObject { ["toolCall"] = id, ["tool"] = name, ["outcome"] = outcome is ToolOutcome.Done ? "ok" : "refused" };
        if (outcome is ToolOutcome.Refused refused)
        {
            done["reason"] = refused.Reason;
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
            : content[..max] + $"\n[Cut: the result was about {content.Length / 4} tokens, over the limit of {Options.MaxToolResultTokens}. Read less: use select, a smaller page or a narrower query.]";
    }

    /// <summary>Answers calls the turn won't run because the session ended.</summary>
    private static string Ended(Run run, IEnumerable<JsonObject> calls)
    {
        NotRun(run, calls, "The person's session ended, so this call didn't run.");
        return "sessionEnded";
    }

    private static void NotRun(Run run, IEnumerable<JsonObject> calls, string why)
    {
        foreach (var call in calls)
        {
            run.Results().Add(Conversation.ResultBlock(Conversation.Text(call["id"])!, new JsonObject { ["notRun"] = true, ["message"] = why }.ToJsonString()));
        }
    }

    /// <summary>The conversation's changeset, made on its first write: <c>named</c>, the person's, titled from their request.</summary>
    private async Task<ToolOutcome?> CreateChangesetAsync(Run run, CancellationToken ct)
    {
        var request = FirstRequest(run.Messages) ?? run.Request.Message ?? "";
        try
        {
            var created = await executor.ExecuteAsync(new CreateChangeset
            {
                Title = Title(request),
                Description = request.Length > 500 ? request[..500] + "…" : request,
            }, new ExecutionOptions(run.Actor), ct).ConfigureAwait(false);
            run.Changeset = created.Id;
            await run.Emit("changeset", new JsonObject { ["id"] = created.Id.ToString(), ["title"] = created.Title }).ConfigureAwait(false);
            return null;
        }
        catch (ProblemException ex)
        {
            return new ToolOutcome.Refused(new JsonObject
            {
                ["error"] = new JsonObject { ["code"] = ex.Problem.Code.WireName(), ["reason"] = ex.Problem.Reason, ["message"] = ex.Problem.Detail ?? ex.Problem.Title },
            }.ToJsonString(), ex.Problem.Reason ?? ex.Problem.Code.WireName());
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
        var input = usage.InputTokenCount ?? 0;
        var read = usage.CachedInputTokenCount ?? 0;
        var write = usage.AdditionalCounts?.TryGetValue(Conversation.CacheWriteCount, out var w) == true ? w : 0;
        return new AssistantTokens(Math.Max(0, input - read - write), write, read, usage.OutputTokenCount ?? 0);
    }

    /// <summary>An opaque key for the person (no id leaves the host): a hash of their user id.</summary>
    private static string PersonKey(string userId) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("aronia-assistant:" + userId)))[..16];

    [LoggerMessage(Level = LogLevel.Warning, Message = "The assistant's model provider failed: {Detail}")]
    private static partial void LogProviderFailed(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "An assistant turn failed unexpectedly.")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
