using Microsoft.AspNetCore.Components;
using Aronia.Forms;
using Aronia.Razor;

namespace Aronia.Forms.Razor;

/// <summary>
/// The base of the views of a form's inputs: the form, the input's ids and names, its answer and its problem. A
/// site's own input view inherits it with its own input type, for example
/// <c>@inherits FormInputView&lt;MyInput&gt;</c>, and reads <see cref="InputId"/>, <see cref="InputName"/>,
/// <see cref="Text"/>, <see cref="Error"/> and <see cref="DescribedBy"/>. A site's view for a built-in input
/// replaces the package's, as any component view does.
/// </summary>
public abstract class FormInputView<T> : ComponentView<T> where T : IFormInput
{
    /// <summary>The form being drawn.</summary>
    [CascadingParameter]
    public FormContext? Form { get; set; }

    [Microsoft.AspNetCore.Components.Inject]
    internal FormMessagesRegistry Messages { get; set; } = null!;

    /// <summary>The text a required input shows after its label, from FormMessages.</summary>
    protected string RequiredIndicator => Messages.For(Context.Locale).RequiredIndicator;

    /// <summary>The form being drawn, or an error when used outside one.</summary>
    protected FormContext Context => Form ?? throw new InvalidOperationException("A form input view is rendered inside a FormView.");

    /// <summary>The control's id, unique in the page.</summary>
    protected string InputId => Context.IdOf(Key);

    /// <summary>The name the control posts under.</summary>
    protected string InputName => Context.NameOf(Key);

    /// <summary>The problem of this input, or null.</summary>
    protected string? Error => Context.ProblemOf(Key);

    /// <summary>The id of this input's error text when it has one.</summary>
    protected string? ErrorId => Error is null ? null : Context.ErrorIdOf(Key);

    /// <summary>The id of this input's help text when it has one.</summary>
    protected string? HelpId => string.IsNullOrEmpty(Value.HelpText) ? null : Context.HelpIdOf(Key);

    /// <summary>What <c>aria-describedby</c> names: the help text and the error text, when present; null when there are none.</summary>
    protected string? DescribedBy
    {
        get
        {
            var ids = new[] { HelpId, ErrorId }.Where(id => id is not null).ToArray();
            return ids.Length == 0 ? null : string.Join(' ', ids);
        }
    }

    /// <summary><c>true</c> when the input has a problem, else null.</summary>
    protected string? Invalid => Error is null ? null : "true";

    /// <summary>
    /// The ARIA attributes of a control: <c>aria-invalid</c> on an error and <c>aria-describedby</c> for the help and
    /// error text. Each is left out when it has nothing to say.
    /// </summary>
    protected IReadOnlyDictionary<string, object> Aria
    {
        get
        {
            var attributes = new Dictionary<string, object>(StringComparer.Ordinal);
            if (Invalid is not null)
            {
                attributes["aria-invalid"] = Invalid;
            }
            if (DescribedBy is not null)
            {
                attributes["aria-describedby"] = DescribedBy;
            }
            return attributes;
        }
    }

    /// <summary><c>true</c> when the input is required, else null.</summary>
    protected string? Required => Value.Required ? "true" : null;

    /// <summary>The visitor's answer for this input.</summary>
    protected FormAnswer Answer => Context.AnswerOf(Key);

    /// <summary>The answer's values, in order.</summary>
    protected IReadOnlyList<string> Values => Answer.Values;

    /// <summary>The answer as one text, or the empty text.</summary>
    protected string Text => Answer.Text ?? (Answer.Values.Count > 0 ? Answer.Values[0] : "");

    /// <summary>Whether a checkbox answer is ticked.</summary>
    protected bool Checked => Answer.IsChecked == true;

    /// <summary>Whether a single choice's option is chosen.</summary>
    protected bool Chosen(string option) => string.Equals(Answer.Text?.Trim(), option, StringComparison.Ordinal);

    /// <summary>Whether one of several choices' options is chosen.</summary>
    protected bool Includes(string option) => Answer.Values.Any(value => string.Equals(value.Trim(), option, StringComparison.Ordinal));

    /// <summary>The browser's autocomplete hint for an input, from its type and its name for integrations.</summary>
    protected string? Autocomplete
    {
        get
        {
            if (Value is EmailInput)
            {
                return "email";
            }
            if (Value is PhoneInput)
            {
                return "tel";
            }
            return (Value.Name ?? "").Trim().ToLowerInvariant() switch
            {
                "name" or "fullname" => "name",
                "email" => "email",
                "phone" or "tel" or "telephone" => "tel",
                "organization" or "organisation" or "company" => "organization",
                "address" or "street" => "street-address",
                "postalcode" or "postcode" or "zip" => "postal-code",
                "city" or "town" => "address-level2",
                "country" => "country-name",
                "url" or "website" => "url",
                _ => null,
            };
        }
    }
}
