using System.Data.Common;
using Aronia.Problems;

namespace Aronia.Core.Tests;

/// <summary>A logged failure names each exception's type, database code and stack trace without any of its messages.</summary>
public sealed class ProblemLogTests
{
    private sealed class DbFailure(string message, string sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }

    [Fact]
    public void An_inner_exception_adds_its_type_sqlstate_and_stack_trace_without_messages()
    {
        var described = ProblemLog.Describe(ThrownWithInner(new DbFailure("secret-inner-message", "23505"), "secret-outer-message"));

        Assert.Contains("InvalidOperationException", described, StringComparison.Ordinal);
        Assert.Contains("DbFailure [23505]", described, StringComparison.Ordinal);
        Assert.True(described.Split(" at ", StringSplitOptions.None).Length - 1 >= 2, described);
        Assert.DoesNotContain("secret-outer-message", described, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-inner-message", described, StringComparison.Ordinal);
    }

    private static Exception ThrownWithInner(Exception inner, string outerMessage)
    {
        try
        {
            throw inner;
        }
        catch (Exception caught)
        {
            try
            {
                throw new InvalidOperationException(outerMessage, caught);
            }
            catch (Exception outer)
            {
                return outer;
            }
        }
    }
}
