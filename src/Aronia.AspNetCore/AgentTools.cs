using System.Text.Json;
using System.Text.Json.Nodes;
using Aronia.Operations;
using Aronia.Problems;

namespace Aronia.AspNetCore;

/// <summary>
/// What the tool servers in the host share (the remote MCP server and the admin assistant, docs/spec/08-agents.md#tools)
/// beside the contract in <c>AgentTools.Contract.cs</c>, which the CLI's stdio server has too: running an operation for a tool
/// and telling the host's problems. Which tools ask a person first is the core's to say (<see cref="ConfirmationRules"/>).
/// </summary>
internal static partial class AgentTools
{
    /// <summary>Binds a call's input and runs it through the executor as <paramref name="actor"/>.</summary>
    public static async Task<OperationOutcome> RunAsync(OperationExecutor executor, Actor actor, OperationDescriptor operation, JsonObject input, bool dryRun, string? confirmToken, CancellationToken ct)
    {
        var value = await executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        return await executor.RunAsync(operation, value, new ExecutionOptions(actor, dryRun) { ConfirmToken = confirmToken }, ct).ConfigureAwait(false);
    }

    /// <summary>A result as a JSON object (anything else goes under <c>result</c>).</summary>
    public static JsonObject Serialize(OperationExecutor executor, OperationDescriptor operation, object? result)
    {
        var node = result is null ? null : JsonSerializer.SerializeToNode(result, executor.Catalog.ResultInfo(operation));
        return node as JsonObject ?? new JsonObject { ["result"] = node };
    }

    /// <summary>Puts the changeset's diff (a page of <c>changesets.diff</c>, read as the same actor) beside it, when the call asked.</summary>
    public static async Task AddDiffAsync(OperationExecutor executor, Actor actor, JsonObject data, JsonNode? changeset, Extras extras, CancellationToken ct)
    {
        if ((!extras.Diff && extras.DiffCursor is null) || executor.Catalog.Find("changesets.diff") is not { } operation)
        {
            return;
        }
        var input = new JsonObject { ["changeset"] = changeset?.DeepClone() };
        if (extras.DiffCursor is { } cursor)
        {
            input["cursor"] = cursor;
        }
        var value = await executor.BindInputAsync(operation, input, actor, ct).ConfigureAwait(false);
        var outcome = await executor.RunAsync(operation, value, new ExecutionOptions(actor), ct).ConfigureAwait(false);
        data["diff"] = Serialize(executor, operation, outcome.Result);
    }

    /// <summary>A problem as a tool's error; <paramref name="withFix"/> says whether the agent is shown its fix.</summary>
    public static JsonObject Error(Problem p, bool withFix) => Error(
        new ToolProblem(p.Code.WireName(), p.Reason, p.Detail ?? p.Title, p.Hint,
            p.Fix is { } fix ? new JsonObject { ["operation"] = fix.Operation, ["input"] = fix.Input.DeepClone() } : null)
        {
            Errors = [.. p.Errors.Select(e => new ToolProblemItem(e.Pointer, e.Code, e.Message, e.Entry?.ToString(), e.Locale,
                e.Detail, e.Hint, e.Title is { } title ? new ToolTitle(title.En, title.Nb) : null))],
            Pages = p.Extensions?["pages"],
        }, withFix);

    private static partial Exception BadInput(string message, string hint) => Fail.Usage(UsageReason.BadInput, message, hint);
}
