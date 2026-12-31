namespace Aronia.Forms.Razor;

/// <summary>What came of one submission, from an in-process call or from the CMS's endpoint.</summary>
internal enum FormOutcomeKind
{
    Sent,
    Problems,
    Unavailable,
    TooMany,
    CmsUnavailable,
    TooLarge,
    Malformed,
}
