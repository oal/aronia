using Aronia.Problems;

namespace Aronia.Core.Tests;

/// <summary>How a problem's detail joins its errors without doubling punctuation.</summary>
public sealed class ProblemTextTests
{
    [Theory]
    [InlineData("Needs a full stop", null, "Needs a full stop.")]
    [InlineData("Has one.", null, "Has one.")]
    [InlineData("Really!", null, "Really!")]
    [InlineData("Why?", null, "Why?")]
    [InlineData("Has one.", "en", "Has one in 'en'.")]
    [InlineData("Really!", "nb", "Really! in 'nb'.")]
    [InlineData("Why?", "en", "Why? in 'en'.")]
    public void An_error_sentence_does_not_double_terminal_punctuation(string message, string? locale, string expected)
    {
        var detail = ProblemText.Detail(new Problem
        {
            Code = ProblemCode.Validation,
            Title = "The entry can't be published",
            Errors = [new ProblemError("/fields/summary", "fieldInvalid", message) { Locale = locale }],
        });
        Assert.Equal(expected, detail);
    }
}
