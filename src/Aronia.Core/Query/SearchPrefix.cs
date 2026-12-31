using System.Globalization;

namespace Aronia.Query;

/// <summary>
/// Search as you type (docs/spec/06-api.md#as-built-m4-b-preview-stacks-batch-and-search): with <c>prefix</c>, the last word of a query that doesn't end in a
/// space also finds the words it begins. The rest of the query keeps web-search syntax and is matched against the search
/// vector (stems, in the locale's configuration); the last word is matched as a prefix of the words as written (the
/// search document's <c>words</c>, in the <c>simple</c> configuration: no stemming, no stop words). Matching it against
/// the stems instead would miss what runs past a short stem ("usin" isn't a prefix of "use", what "using" is indexed as)
/// and find what a stem cut short ("postgres" past "post", what "posts" is indexed as).
/// </summary>
public static class SearchPrefix
{
    /// <summary>The shortest last word that is matched as a prefix: one letter would find most of a site.</summary>
    public const int MinLength = 2;

    /// <summary>
    /// The query split for a prefix search: <paramref name="Head"/> in web-search syntax (empty when the query is one
    /// word) and <paramref name="Word"/>, the last word as typed (letters, digits and combining marks only).
    /// </summary>
    public sealed record Split(string Head, string Word)
    {
        /// <summary>The word as a prefix, a <c>to_tsquery</c> text for the <c>simple</c> configuration (<c>'redir':*</c>).</summary>
        public string Prefix => $"'{Word}':*";
    }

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
        return new Split(head.Trim(), word);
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
