using System.Globalization;
using System.Text;

namespace Aronia.Query;

/// <summary>
/// Search as you type (docs/spec/06-api.md#search): with <c>prefix</c>, the last word of a query that doesn't end in a
/// space also finds the words it begins. The rest of the query keeps web-search syntax; the last word becomes a
/// <c>to_tsquery</c> of its own: the word as a prefix, or one of its last few shortenings as a whole word, because the
/// index holds stems and an unfinished word can run past its stem ("searchin" is past "search", which is what
/// "searching" is indexed as).
/// </summary>
public static class SearchPrefix
{
    /// <summary>The shortest last word that is matched as a prefix: one letter would find most of a site.</summary>
    public const int MinLength = 2;

    /// <summary>How many letters an unfinished word may have past its stem ("configurati" past "configur").</summary>
    public const int MaxShortening = 3;

    /// <summary>The shortest shortening that is tried as a whole word.</summary>
    public const int MinShortening = 4;

    /// <summary>
    /// The query split for a prefix search: <paramref name="Head"/> in web-search syntax (empty when the query is one
    /// word), and <paramref name="Last"/> as a <c>to_tsquery</c> text (<c>'searchin':* | 'searchi' | 'search' | 'searc'</c>).
    /// </summary>
    public sealed record Split(string Head, string Last);

    /// <summary>
    /// The query split for a prefix search, or null when its last word can't be a prefix: the query ends in a space or a
    /// quote, the word is inside a phrase or excluded (<c>-word</c>), is <c>or</c>, has other characters than letters and
    /// digits, or is shorter than <see cref="MinLength"/>.
    /// </summary>
    public static Split? Of(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var end = text.Length;
        var start = end;
        while (start > 0 && IsWordChar(text, start - 1))
        {
            start--;
        }
        var word = text[start..end];
        if (word.Length < MinLength || (start > 0 && !char.IsWhiteSpace(text[start - 1])))
        {
            return null;
        }
        var head = text[..start];
        if (head.Count(c => c == '"') % 2 == 1 || string.Equals(word, "or", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var last = new StringBuilder();
        last.Append('\'').Append(word).Append("':*");
        var letters = StringInfo.ParseCombiningCharacters(word);
        for (var cut = 1; cut <= MaxShortening && letters.Length - cut >= MinShortening; cut++)
        {
            last.Append(" | '").Append(word, 0, letters[letters.Length - cut]).Append('\'');
        }
        return new Split(head.Trim(), last.ToString());
    }

    private static bool IsWordChar(string text, int at)
    {
        var c = text[at];
        return char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }
}
