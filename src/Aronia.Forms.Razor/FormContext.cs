using Aronia.Forms;

namespace Aronia.Forms.Razor;

/// <summary>
/// The form a <see cref="FormView"/> is drawing: its ids, the names its answers post under, and the visitor's
/// answers and problems, for the input views. A site's own view for an input gets it as a cascading parameter
/// (<see cref="FormInputView{T}.Form"/>), or with <c>[CascadingParameter] public FormContext? Form</c>.
/// </summary>
public sealed class FormContext
{
    private static readonly FormAnswer Empty = new([]);

    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);

    internal FormContext(Guid formId, string instance, string locale, string page, bool preview, FormEntry form,
        IReadOnlyDictionary<string, FormAnswer> answers, IReadOnlyDictionary<string, string> problems)
    {
        FormId = formId;
        Instance = instance;
        Locale = locale;
        Page = page;
        Preview = preview;
        Answers = answers;
        Problems = problems;
        var index = 0;
        foreach (var component in form.Inputs)
        {
            var key = component.Key ?? "";
            _ids.TryAdd(key, $"aronia-form-{formId:N}-{instance}-{index}");
            index++;
        }
    }

    /// <summary>The form entry's id.</summary>
    public Guid FormId { get; }

    /// <summary>The form's place on the page: <c>0</c>, <c>1</c>, … when a page has several.</summary>
    public string Instance { get; }

    /// <summary>The visitor's locale.</summary>
    public string Locale { get; }

    /// <summary>The path of the page the form is on.</summary>
    public string Page { get; }

    /// <summary>Whether the form is drawn in a preview.</summary>
    public bool Preview { get; }

    /// <summary>The answers the visitor posted, by input key; empty on a fresh page.</summary>
    public IReadOnlyDictionary<string, FormAnswer> Answers { get; }

    /// <summary>The problems by input key; empty when all answers passed.</summary>
    public IReadOnlyDictionary<string, string> Problems { get; }

    /// <summary>The name an input's control posts under: <c>answers[&lt;key&gt;]</c>.</summary>
    public string NameOf(string? key) => $"answers[{key ?? ""}]";

    /// <summary>The id of an input's control, unique for this form and its place on the page.</summary>
    public string IdOf(string? key) => _ids.TryGetValue(key ?? "", out var id) ? id : $"aronia-form-{FormId:N}-{Instance}-input";

    /// <summary>The id of an input's error text.</summary>
    public string ErrorIdOf(string? key) => IdOf(key) + "-error";

    /// <summary>The id of an input's help text.</summary>
    public string HelpIdOf(string? key) => IdOf(key) + "-help";

    /// <summary>The id of the form's summary of problems.</summary>
    public string SummaryId => $"aronia-form-{FormId:N}-{Instance}-errors";

    /// <summary>The answer for an input, or an empty one.</summary>
    public FormAnswer AnswerOf(string? key) => Answers.TryGetValue(key ?? "", out var answer) ? answer : Empty;

    /// <summary>The problem of an input, or null.</summary>
    public string? ProblemOf(string? key) => Problems.TryGetValue(key ?? "", out var problem) ? problem : null;
}
