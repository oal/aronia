namespace Aronia.Forms.Razor;

/// <summary>The answer a submission got, before it is written for a fetch or as a page.</summary>
internal sealed record FormOutcome(FormOutcomeKind Kind, string? SuccessMessage = null, string? SuccessPage = null,
    IReadOnlyDictionary<string, string>? Problems = null, string? RetryAfter = null, IReadOnlyDictionary<string, string>? Headers = null);
