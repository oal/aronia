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
    [InlineData("^(?<m>[a-z]+)$", "main\n", false)]
    public void A_dollar_is_the_end_of_the_text(string pattern, string text, bool matches) =>
        Assert.Equal(matches, Regex.IsMatch(text, PatternEnd.For(pattern, text), RegexOptions.CultureInvariant));

    [Fact]
    public void A_text_without_a_final_newline_and_a_class_read_wrongly_keep_the_pattern_as_written()
    {
        Assert.Equal("^a$", PatternEnd.For("^a$", "a"));
        Assert.Equal("^a$", PatternEnd.For("^a$", ""));
        // \c] is a control character, so its ] doesn't end the class.
        Assert.Equal(@"^[\c]$]$", PatternEnd.For(@"^[\c]$]$", "$\n"));
    }
}
