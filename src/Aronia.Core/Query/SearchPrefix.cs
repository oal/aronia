using System.Globalization;
using System.Text;

namespace Aronia.Query;

/// <summary>
/// Search as you type (docs/spec/06-api.md#search): with <c>prefix</c>, the last word of a query that doesn't end in a
/// space also finds the words it begins. The rest of the query keeps web-search syntax; the last word becomes a
/// <c>to_tsquery</c> of its own, in two parts joined by OR. <see cref="Split.Prefix"/> is the word as a prefix in the
/// <c>simple</c> configuration, which drops no stop words, so "do" finds "document" and "in" "install".
/// <see cref="Split.Last"/> is in the locale's: the word's stem as a prefix, or one of its last few shortenings as a
/// whole word, because the index holds stems and an unfinished word can run past its stem ("searchin" is past "search",
/// which is what "searching" is indexed as, and "configuratio" past "configur").
/// </summary>
public static class SearchPrefix
{
    /// <summary>The shortest last word that is matched as a prefix: one letter would find most of a site.</summary>
    public const int MinLength = 2;

    /// <summary>How many letters an unfinished word may have past its stem ("configuratio" past "configur").</summary>
    public const int MaxShortening = 5;

    /// <summary>The shortest shortening that is tried as a whole word.</summary>
    public const int MinShortening = 4;

    /// <summary>
    /// The query split for a prefix search: <paramref name="Head"/> in web-search syntax (empty when the query is one
    /// word), <paramref name="Prefix"/> the last word as a prefix for the <c>simple</c> configuration (<c>'do':*</c>), and
    /// <paramref name="Last"/> as a <c>to_tsquery</c> text for the locale's (<c>'searchin':* | 'searchi' | 'search' | 'searc'</c>).
    /// </summary>
    public sealed record Split(string Head, string Prefix, string Last);

    /// <summary>
    /// The query split for a prefix search, or null when its last word can't be a prefix: the query ends in a space or a
    /// quote, the word is inside a phrase or excluded (<c>-word</c>), is <c>or</c> or follows one (joining it to the rest
    /// with AND would undo the OR), has other characters than letters and digits, or is shorter than <see cref="MinLength"/>.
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
        if (head.Count(c => c == '"') % 2 == 1 || string.Equals(word, "or", StringComparison.OrdinalIgnoreCase) || EndsWithOr(head))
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
        return new Split(head.Trim(), $"'{word}':*", last.ToString());
    }

    /// <summary>Whether the text's last word is <c>or</c>, the operator.</summary>
    private static bool EndsWithOr(string head)
    {
        var text = head.TrimEnd();
        return text.Length >= 2 && string.Equals(text[^2..], "or", StringComparison.OrdinalIgnoreCase) && (text.Length == 2 || char.IsWhiteSpace(text[^3]));
    }

    private static bool IsWordChar(string text, int at)
    {
        var c = text[at];
        return char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }
}
