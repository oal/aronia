using System.Globalization;
using Aronia.Storage;

namespace Aronia.Forms;

/// <summary>
/// The short summary the inbox list shows for a submission: the first <see cref="MaxItems"/> answers that aren't empty,
/// in the form's order, each with its label and the first line of its text, cut to <see cref="MaxLength"/> characters
/// without splitting a character. A choice gives its labels; checkboxes are left out. It is visitor text like any
/// answer: it is kept only in the forms table and shown only with forms.readSubmissions.
/// </summary>
internal static class FormSummaryBuilder
{
    /// <summary>The most answers in a summary.</summary>
    public const int MaxItems = 3;

    /// <summary>The most characters of an answer's text in a summary.</summary>
    public const int MaxLength = 120;

    public static IReadOnlyList<FormSubmissionSummaryItem> Of(IReadOnlyList<FormSubmissionAnswer> answers)
    {
        ArgumentNullException.ThrowIfNull(answers);
        var summary = new List<FormSubmissionSummaryItem>(MaxItems);
        foreach (var answer in answers)
        {
            if (summary.Count == MaxItems)
            {
                break;
            }
            // A checkbox's agreed text is always something like "I agree", which tells nothing.
            if (answer.AgreedText is not null)
            {
                continue;
            }
            var value = FormCsv.ValueOf(answer);
            if (value.Length == 0)
            {
                continue;
            }
            var line = FirstLine(value);
            if (line.Length == 0)
            {
                continue;
            }
            summary.Add(new FormSubmissionSummaryItem(answer.Label, Cut(line)));
        }
        return summary;
    }

    /// <summary>The first line of a text, before a line break.</summary>
    public static string FirstLine(string text)
    {
        var cut = text.IndexOfAny(['\r', '\n']);
        return cut < 0 ? text : text[..cut];
    }

    /// <summary>The text's first <see cref="MaxLength"/> characters, never splitting a character (a grapheme cluster).</summary>
    public static string Cut(string line)
    {
        var info = new StringInfo(line);
        return info.LengthInTextElements <= MaxLength ? line : info.SubstringByTextElements(0, MaxLength);
    }
}
