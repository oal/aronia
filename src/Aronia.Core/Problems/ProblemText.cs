namespace Aronia.Problems;

/// <summary>How a problem's detail is built from its errors' titles without doubling punctuation.</summary>
internal static class ProblemText
{
    /// <summary>A problem's detail, or when it has none, its errors' sentences as the core's field rules write them.</summary>
    public static string Detail(Problem problem) =>
        problem.Detail ?? (problem.Errors.Count > 0 ? Sentences(problem.Errors) : problem.Title);

    /// <summary>The errors as sentences, each with its locale when it has one.</summary>
    public static string Sentences(IEnumerable<ProblemError> errors) => string.Join(" ", errors.Select(Sentence));

    private static string Sentence(ProblemError error)
    {
        var text = error.Message.TrimEnd();
        var stop = text.EndsWith('.');
        if (stop)
        {
            text = text[..^1];
        }
        return error.Locale is { } locale ? $"{text} in '{locale}'." : $"{text}.";
    }
}
