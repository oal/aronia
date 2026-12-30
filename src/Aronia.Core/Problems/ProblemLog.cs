using System.Data.Common;

namespace Aronia.Problems;

/// <summary>
/// What a failure says in a log without its message, which may hold content: a problem's code and reason, or another
/// exception's type, SQLSTATE when the database gave one, and stack trace.
/// </summary>
internal static class ProblemLog
{
    public static string Describe(Exception exception)
    {
        if (exception is ProblemException problem)
        {
            return problem.Problem.Code.WireName() + (problem.Problem.Reason is { Length: > 0 } reason ? $" ({reason})" : "");
        }
        var state = SqlState(exception);
        var type = exception.GetType().Name;
        return (state is null ? type : $"{type} [{state}]") + Environment.NewLine + (exception.StackTrace ?? "(no stack trace)");
    }

    private static string? SqlState(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DbException { SqlState: { Length: > 0 } state })
            {
                return state;
            }
        }
        return null;
    }
}
