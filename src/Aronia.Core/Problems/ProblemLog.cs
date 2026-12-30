using System.Data.Common;
using System.Globalization;

namespace Aronia.Problems;

/// <summary>
/// What a failure says in a log without its message, which may hold content: a problem's code and reason, or each
/// exception's type, SQLSTATE or SQLite code, and stack trace.
/// </summary>
internal static class ProblemLog
{
    public static string Describe(Exception exception)
    {
        var described = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            described.Add(DescribeOne(current));
        }
        return string.Join(Environment.NewLine, described);
    }

    private static string DescribeOne(Exception exception)
    {
        if (exception is ProblemException problem)
        {
            return problem.Problem.Code.WireName() + (problem.Problem.Reason is { Length: > 0 } reason ? $" ({reason})" : "");
        }
        var state = exception is DbException { SqlState: { Length: > 0 } sqlState } ? sqlState : null;
        var code = state ?? SqliteCodes(exception);
        var type = exception.GetType().Name;
        return (code is null ? type : $"{type} [{code}]") + Environment.NewLine + (exception.StackTrace ?? "(no stack trace)");
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "SQLite's provider exception keeps its public code properties; its message is never read.")]
    private static string? SqliteCodes(Exception exception)
    {
        var type = exception.GetType();
        if (type.FullName != "Microsoft.Data.Sqlite.SqliteException")
        {
            return null;
        }
        var primary = type.GetProperty("SqliteErrorCode")?.GetValue(exception);
        var extended = type.GetProperty("SqliteExtendedErrorCode")?.GetValue(exception);
        if (primary is not int code)
        {
            return extended is int only ? only.ToString(CultureInfo.InvariantCulture) : null;
        }
        return extended is int more && more != code
            ? string.Create(CultureInfo.InvariantCulture, $"{code}/{more}")
            : code.ToString(CultureInfo.InvariantCulture);
    }
}
