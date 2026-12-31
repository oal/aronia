using Aronia.Forms;

namespace Aronia.Forms.Razor;

/// <summary>One problem of a form, in the form's order, with the input's label and ids.</summary>
/// <param name="Key">The input's key.</param>
/// <param name="Label">The input's label in the visitor's language.</param>
/// <param name="Message">The problem's message in the visitor's language.</param>
/// <param name="InputId">The id of the input's first control.</param>
/// <param name="ErrorId">The id of the input's error element.</param>
public sealed record FormProblem(string Key, string Label, string Message, string InputId, string ErrorId);

/// <summary>
/// The form a <see cref="FormView"/> is drawing: its ids, names, kept answers, problems in the form's order, hidden
/// fields, state and script address. It is a cascading parameter of every input view, and the parameter of
/// <see cref="FormView.ChildContent"/>.
/// </summary>
public sealed class FormContext
{
    private static readonly FormAnswer Empty = new([]);

    private readonly Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, string> _problems;

    internal FormContext(FormEntry form, Guid formId, string instance, string locale, string page, bool preview,
        bool sent, string? sentMessage, bool notice, FormMessages messages,
        IReadOnlyDictionary<string, FormAnswer> answers, IReadOnlyDictionary<string, string> problems)
    {
        FormId = formId;
        Instance = instance;
        Locale = locale;
        Page = page;
        Preview = preview;
        Sent = sent;
        SentMessage = sentMessage;
        Notice = notice;
        NoticeMessage = messages.TryAgain;
        PreviewMessage = messages.Preview;
        ErrorSummaryText = messages.ErrorSummary;
        TryAgainText = messages.TryAgain;
        CannotSendText = messages.CannotSend;
        RequiredText = messages.RequiredIndicator;
        SubmitText = form.SubmitText;
        Answers = answers;
        _problems = problems;

        var ordered = new List<FormProblem>();
        var index = 0;
        foreach (var component in form.Inputs)
        {
            var key = component.Key ?? "";
            var id = $"aronia-form-{formId:N}-{instance}-{index}";
            _ids.TryAdd(key, id);
            if (problems.TryGetValue(key, out var message))
            {
                ordered.Add(new FormProblem(key, component.Value?.Label ?? "", message, id, id + "-error"));
            }
            index++;
        }
        foreach (var (key, message) in problems)
        {
            if (!_ids.ContainsKey(key))
            {
                ordered.Add(new FormProblem(key, "", message, "", ""));
            }
        }
        Problems = ordered;

        HiddenFields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["form"] = formId.ToString(),
            ["locale"] = locale,
            ["page"] = page,
            ["instance"] = instance,
        };
        FormAttributes = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["method"] = "post",
            ["action"] = FormRoutes.SubmitPath,
            ["class"] = "aronia-form-form",
            ["novalidate"] = true,
            ["data-aronia-form"] = "",
            ["data-aronia-endpoint"] = FormRoutes.SubmitPath,
            ["data-aronia-try-again"] = messages.TryAgain,
            ["data-aronia-cannot-send"] = messages.CannotSend,
            ["data-aronia-summary"] = messages.ErrorSummary,
            ["data-aronia-summary-id"] = SummaryId,
        };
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

    /// <summary>Whether the sent message is shown (the sent cookie and the <c>aronia_form</c> query parameter are both present).</summary>
    public bool Sent { get; }

    /// <summary>The message shown after sending, or null when nothing was sent.</summary>
    public string? SentMessage { get; }

    /// <summary>Whether to ask the visitor to try again: too many submissions, or the CMS didn't answer.</summary>
    public bool Notice { get; }

    /// <summary>The text that asks the visitor to try again.</summary>
    public string NoticeMessage { get; }

    /// <summary>The note a preview shows: everything is checked, nothing is sent or stored.</summary>
    public string PreviewMessage { get; }

    /// <summary>The heading of the summary of problems.</summary>
    public string ErrorSummaryText { get; }

    /// <summary>The message that asks to try again.</summary>
    public string TryAgainText { get; }

    /// <summary>The message when the form can't be sent (400, 404 or 413).</summary>
    public string CannotSendText { get; }

    /// <summary>The short text after a required label.</summary>
    public string RequiredText { get; }

    /// <summary>The text on the send button.</summary>
    public string SubmitText { get; }

    /// <summary>The address a form posts to: <c>/__aronia/form</c>.</summary>
    public string Endpoint => FormRoutes.SubmitPath;

    /// <summary>The address of the form's script.</summary>
    public string ScriptUrl => EmbeddedFormsScript.File.Url;

    /// <summary>The hidden fields a form posts: <c>form</c>, <c>locale</c>, <c>page</c> and <c>instance</c>.</summary>
    public IReadOnlyDictionary<string, string> HiddenFields { get; }

    /// <summary>The attributes of the form element, including the ones the script reads.</summary>
    public IReadOnlyDictionary<string, object> FormAttributes { get; }

    /// <summary>The problems in the form's input order; empty when all answers passed.</summary>
    public IReadOnlyList<FormProblem> Problems { get; }

    /// <summary>The answers the visitor posted, by input key; empty on a fresh page.</summary>
    public IReadOnlyDictionary<string, FormAnswer> Answers { get; }

    /// <summary>The name an input's control posts under: <c>answers[&lt;key&gt;]</c>.</summary>
    public string NameOf(string? key) => $"answers[{key ?? ""}]";

    /// <summary>The id of an input's first control, unique for this form and its place on the page.</summary>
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
    public string? ProblemOf(string? key) => _problems.TryGetValue(key ?? "", out var problem) ? problem : null;
}
