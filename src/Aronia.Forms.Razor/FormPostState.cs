using Aronia.Forms;

namespace Aronia.Forms.Razor;

/// <summary>
/// What a form post asked to show when it is answered with the page again: the answers kept, the problems of one
/// input, or the notice that asks the visitor to try again. One request has one form's state.
/// </summary>
internal sealed class FormPostState
{
    private static readonly IReadOnlyDictionary<string, FormAnswer> NoAnswers = new Dictionary<string, FormAnswer>(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, string> NoProblems = new Dictionary<string, string>(StringComparer.Ordinal);

    public Guid? FormId { get; private set; }

    public string? Instance { get; private set; }

    public IReadOnlyDictionary<string, FormAnswer> Answers { get; private set; } = NoAnswers;

    public IReadOnlyDictionary<string, string> Problems { get; private set; } = NoProblems;

    public bool Notice { get; private set; }

    public void Set(Guid formId, string? instance, IReadOnlyDictionary<string, FormAnswer> answers, IReadOnlyDictionary<string, string> problems, bool notice)
    {
        FormId = formId;
        Instance = instance ?? "0";
        Answers = answers;
        Problems = problems;
        Notice = notice;
    }

    public bool Matches(Guid formId, string instance) => FormId == formId && string.Equals(Instance, instance, StringComparison.Ordinal);
}
