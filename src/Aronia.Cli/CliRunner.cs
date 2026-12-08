using Aronia.Cli.Output;

namespace Aronia.Cli;

/// <summary>Runs a command body and turns every way it can end into the output contract and an exit code.</summary>
internal static class CliRunner
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The last resort that keeps the output contract.")]
    public static async Task<int> RunAsync(CliOutput output, Func<Task<int>> body, CancellationToken cancellationToken)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (CliProblemException e)
        {
            output.Problem(e.Problem);
            return e.Problem.ExitCode;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            var problem = new CliProblem("cancelled", "cancelled", "Cancelled.");
            if (output.IsJson)
            {
                output.Problem(problem);
            }
            return problem.ExitCode;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            var problem = new CliProblem("internal", "fileSystem", e.Message, Hint: "Check the path and its permissions.");
            output.Problem(problem);
            return problem.ExitCode;
        }
        catch (Exception e)
        {
            // Anything else is a bug in the CLI. It still ends in the envelope and exit code 1, never a raw stack trace.
            var problem = new CliProblem("internal", "unexpected", $"The CLI failed unexpectedly: {e.Message}",
                Hint: "This is a bug in aronia. Please report it with the command you ran.",
                Details: new System.Text.Json.Nodes.JsonObject { ["exception"] = e.GetType().FullName });
            output.Problem(problem);
            return problem.ExitCode;
        }
    }
}
