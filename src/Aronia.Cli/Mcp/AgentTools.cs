namespace Aronia.Cli.Mcp;

/// <summary>The CLI's part of the shared tool contract (<c>AgentTools.Contract.cs</c>, compiled in from the host): its own problems.</summary>
internal static partial class AgentTools
{
    private static partial Exception BadInput(string message, string hint) =>
        new CliProblemException(new CliProblem("usage", "badInput", message, Hint: hint));

    /// <summary>A CLI problem as a tool's error. What the server said beside it (its errors, a treeCycle's pages) is in the problem's details, which the caller adds.</summary>
    public static System.Text.Json.Nodes.JsonObject Error(CliProblem p) =>
        Error(new ToolProblem(p.Code, p.Reason, p.Message, p.Hint, p.Fix), withFix: true);
}
