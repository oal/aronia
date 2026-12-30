using Aronia.Forms;
using Aronia.Razor;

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
        Instance = instance ?? "";
        Answers = answers;
        Problems = problems;
        Notice = notice;
    }

    public bool Matches(Guid formId, string instance) => FormId == formId && string.Equals(Instance, instance, StringComparison.Ordinal);
}

/// <summary>Numbers the forms of one rendered page, so two forms or the same one twice have unique ids and the post says which one.</summary>
internal sealed class FormRenderSession
{
    private int _next;

    public int NextIndex() => _next++;
}

/// <summary>Keeps a request that carries a form's sent cookie, or the query parameter of the page after a 303, out of the page cache.</summary>
internal sealed class FormSentBypass : IPageCacheBypass
{
    public bool Bypass(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Cookies.ContainsKey(FormSentCookie.Name) || FormSentQuery.IsPresent(context.Request);
    }
}
