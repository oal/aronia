namespace Aronia.Forms;

/// <summary>
/// What a site sends to submit a form: the submission's id, the form, the site, the language, the page's address,
/// the answers by input key and the hidden input's value. A preview token makes the service read that preview and
/// store nothing.
/// </summary>
public sealed record FormSubmissionRequest
{
    /// <summary>The submission's id, a UUID. One id stores one submission, and a repeat gets the first result.</summary>
    public required Guid Id { get; init; }

    /// <summary>The form entry's id.</summary>
    public required Guid Form { get; init; }

    /// <summary>The site the form belongs to.</summary>
    public required string Site { get; init; }

    /// <summary>The language the form was posted in.</summary>
    public required string Locale { get; init; }

    /// <summary>The page's address, where the form was shown.</summary>
    public required string Page { get; init; }

    /// <summary>The posted answers by input key: a string, or a list of strings for a multiple choice.</summary>
    public required IReadOnlyDictionary<string, FormAnswer> Answers { get; init; }

    /// <summary>The hidden input's value: anything in it is suspected spam.</summary>
    public string? Hidden { get; init; }

    /// <summary>A preview token. With one the form is read in that preview, everything is checked and nothing is stored or sent.</summary>
    public string? PreviewToken { get; init; }

    /// <summary>The visitor's visibility groups: null for a visitor who isn't signed in, empty for one signed in in no group.</summary>
    public IReadOnlyCollection<string>? VisitorGroups { get; init; }

    /// <summary>The visitor's address, given only to a site's own spam check and never stored or logged.</summary>
    public string? VisitorAddress { get; init; }
}

/// <summary>What the submission service did.</summary>
public enum FormSubmissionStatus
{
    /// <summary>The form accepted the answers: sent, with what happens after.</summary>
    Sent,

    /// <summary>Some answers have problems, by input key, in the visitor's language. Nothing is stored.</summary>
    Problems,

    /// <summary>The form isn't available on the site in the language, or its visibility doesn't admit the visitor.</summary>
    Unavailable,
}

/// <summary>The answer to a submission: sent with what happens after, problems by input key, or unavailable.</summary>
public sealed record FormSubmissionResult
{
    public required FormSubmissionStatus Status { get; init; }

    /// <summary>The message shown in the form's place after sending (the form's, as it was when first sent).</summary>
    public string? SuccessMessage { get; init; }

    /// <summary>The page to go to after sending, as a path; null for none.</summary>
    public string? SuccessPage { get; init; }

    /// <summary>The problems by input key, each a message in the visitor's language; empty when there are none.</summary>
    public IReadOnlyDictionary<string, string> Problems { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Whether this submission was stored (false in preview, and false when there were problems or it wasn't available).</summary>
    public bool Stored { get; init; }

    public static FormSubmissionResult Sent(string successMessage, string? successPage, bool stored) => new()
    {
        Status = FormSubmissionStatus.Sent,
        SuccessMessage = successMessage,
        SuccessPage = successPage,
        Stored = stored,
    };

    public static FormSubmissionResult WithProblems(IReadOnlyDictionary<string, string> problems) => new()
    {
        Status = FormSubmissionStatus.Problems,
        Problems = problems,
    };

    public static FormSubmissionResult Unavailable { get; } = new() { Status = FormSubmissionStatus.Unavailable };
}

/// <summary>A site's own spam check, such as a captcha service, registered in DI as an <see cref="IFormSpamCheck"/>.</summary>
public interface IFormSpamCheck
{
    /// <summary>Whether the submission looks like spam. A check that throws or takes more than five seconds counts as not spam.</summary>
    ValueTask<bool> IsSpamAsync(FormSpamCheckContext context, CancellationToken cancellationToken);
}

/// <summary>What a site's spam check sees. It holds the visitor's answers and address, so it must not log them or store them.</summary>
public sealed record FormSpamCheckContext
{
    /// <summary>The submission's id.</summary>
    public required Guid SubmissionId { get; init; }

    /// <summary>The form entry's id.</summary>
    public required Guid Form { get; init; }

    /// <summary>The form's title, in its language.</summary>
    public required string FormTitle { get; init; }

    /// <summary>The site the form belongs to.</summary>
    public required string Site { get; init; }

    /// <summary>The language posted.</summary>
    public required string Locale { get; init; }

    /// <summary>The page's address, where the form was shown.</summary>
    public required string Page { get; init; }

    /// <summary>The hidden input's value, or null.</summary>
    public string? Hidden { get; init; }

    /// <summary>The answers as posted, by input key, with preview marks removed.</summary>
    public required IReadOnlyDictionary<string, FormAnswer> Answers { get; init; }

    /// <summary>The visitor's address from the request, when the site sent one; null otherwise.</summary>
    public string? VisitorAddress { get; init; }
}

/// <summary>Rules for the request's text: characters that can't be used, and the page address.</summary>
internal static class FormText
{
    /// <summary>The most characters of a page address kept for spam checks.</summary>
    public const int MaxPageLength = 2048;

    /// <summary>Whether the text has no NUL and no unpaired surrogate.</summary>
    public static bool IsUsable(string? text) => text is null || !FormInputChecker.HasUnusableCharacters([text]);

    /// <summary>
    /// The page address as spam checks get it: the query and fragment dropped, then cut to <see cref="MaxPageLength"/>
    /// without splitting a surrogate pair. The caller checks the text is usable first.
    /// </summary>
    public static string Page(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var path = text.Trim();
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            path = path[..cut];
        }
        if (path.Length > MaxPageLength)
        {
            var length = MaxPageLength;
            if (char.IsHighSurrogate(path[length - 1]))
            {
                length--;
            }
            path = path[..length];
        }
        return path;
    }
}
