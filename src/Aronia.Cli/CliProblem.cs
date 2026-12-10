using System.Text.Json.Nodes;

namespace Aronia.Cli;

/// <summary>
/// A failure the CLI reports in the error envelope: the same <c>code</c> set as the API's problems
/// (docs/spec/06-api.md#errors), with a reason, a hint and, when there is one, a fix.
/// </summary>
/// <param name="Code">The API's problem code: <c>usage</c>, <c>not_found</c>, <c>unavailable</c> and so on.</param>
/// <param name="Reason">A camelCase reason. Server problems keep the server's reason.</param>
/// <param name="Fix">
/// A machine-applicable next step. Problems from the server carry <c>{ operation, input }</c>; problems the CLI
/// finds itself carry <c>{ command }</c>, a command line to run, which starts as the CLI was started
/// (<see cref="Invocation.Fix"/>).
/// </param>
internal sealed record CliProblem(
    string Code,
    string Reason,
    string Message,
    string? Hint = null,
    JsonObject? Fix = null,
    JsonObject? Details = null)
{
    /// <summary>The exit code for a problem code (docs/spec/08-agents.md#output-contract).</summary>
    public int ExitCode => Code switch
    {
        "not_found" => ExitCodes.NotFound,
        "refused" => ExitCodes.Refused,
        "unavailable" or "rate_limited" => ExitCodes.Unavailable,
        "conflict" or "validation" => ExitCodes.Conflict,
        "needs_confirmation" => ExitCodes.NeedsConfirmation,
        "unauthenticated" => ExitCodes.Unauthenticated,
        "cancelled" => ExitCodes.Cancelled,
        _ => ExitCodes.UsageOrInternal,
    };

    /// <summary>A fix that runs a whole command line. For the CLI's own commands use <see cref="Invocation.Fix"/>.</summary>
    public static JsonObject Command(string commandLine) => new() { ["command"] = commandLine };
}

/// <summary>Thrown inside a command to stop it with a problem.</summary>
internal sealed class CliProblemException(CliProblem problem) : Exception(problem.Message)
{
    public CliProblem Problem { get; } = problem;
}

internal static class ExitCodes
{
    public const int Ok = 0;
    public const int UsageOrInternal = 1;
    public const int NotFound = 2;
    public const int Refused = 3;
    public const int Unavailable = 4;
    public const int Conflict = 5;
    public const int NeedsConfirmation = 6;
    public const int Unauthenticated = 8;
    public const int Cancelled = 130;
}
