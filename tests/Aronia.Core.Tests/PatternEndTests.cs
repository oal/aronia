using System.Text.RegularExpressions;
using Aronia.Content;

namespace Aronia.Core.Tests;

/// <summary><c>$</c> in a <c>[Pattern]</c> or an input schema's pattern is the end of the text, not before a final newline (#362).</summary>
public sealed class PatternEndTests
{
    [Theory]
    [InlineData("^[a-z]+$", "main", true)]
    [InlineData("^[a-z]+$", "main\n", false)]
    [InlineData("^[a-z]+$", "main\n\n", false)]
    [InlineData("^(?:a$|b$)", "b\n", false)]
    [InlineData("^/.*$", "/about\n", false)]
    // The newline is part of what the pattern allows, or nothing says where the text ends.
    [InlineData(@"^[a-z\s]+$", "main\n", true)]
    [InlineData("^[a-z]+", "main\n", true)]
    [InlineData("main", "main\n", true)]
    // A $ that isn't an anchor stays a dollar sign.
    [InlineData(@"^\$\n$", "$\n", true)]
    [InlineData(@"^\\$", "\\\n", false)]
    [InlineData(@"^[$]\n$", "$\n", true)]
    [InlineData(@"^[]$]+\n$", "]$\n", true)]
    [InlineData(@"^[^]$]\n$", "a\n", true)]
    [InlineData(@"^[a-z$-[aeiou]]\n$", "$\n", true)]
    [InlineData(@"^[a-z-[aeiou]]$", "b\n", false)]
    [InlineData(@"^[[$]\n$", "$\n", true)]
    [InlineData(@"^[-[$]$", "$\n", false)]
    [InlineData(@"^[a\-[$]$", "$\n", false)]
    [InlineData(@"^[^-[a]$", "b\n", false)]
    // Multiline mode asks for the end of a line.
    [InlineData("(?m)^[a-z]+$", "main\n", true)]
    [InlineData("(?im-s:^[a-z]+$)", "Main\n", true)]
    [InlineData("(?s-m)^[a-z]+$", "main\n", false)]
    [InlineData("^(?m:[a-z]+$)", "main\n", true)]
    [InlineData("^(?m:a$)\n[a-z]+$", "a\nmain\n", false)]
    [InlineData("^(?<m>[a-z]+)$", "main\n", false)]
    // As in .NET otherwise: \Z allows a final newline, and \z is the end whatever comes before it.
    [InlineData(@"^[a-z]+\Z", "main\n", true)]
    [InlineData(@"^a\n\z", "a\n", true)]
    [InlineData(@"\A(?:- .+\n)+\z", "- a\n- b\n", true)]
    [InlineData(@"^[\s\S]{1,4}\z", "abc\n", true)]
    public void A_dollar_is_the_end_of_the_text(string pattern, string text, bool matches) =>
        Assert.Equal(matches, PatternEnd.IsMatch(new Regex(pattern, RegexOptions.CultureInvariant), text));

    /// <summary>What the second match costs: a pattern with a <c>$</c> that counts newlines sees one more.</summary>
    [Theory]
    [InlineData(@"^a(\n\n)?$", "a\n", true)]
    [InlineData(@"^(?![\s\S]{3})[\s\S]*$", "a\n", false)]
    public void A_pattern_that_counts_the_last_newlines_can_be_judged_by_one_more(string pattern, string text, bool matches) =>
        A_dollar_is_the_end_of_the_text(pattern, text, matches);
}
