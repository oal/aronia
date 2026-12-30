using Aronia;

[assembly: ContentPackage("form")]

namespace Aronia.Forms;

/// <summary>
/// A component in a form that asks for one thing, such as an email address or a choice. A site adds its own
/// input with a record that implements this interface and overrides <see cref="Check"/>.
/// </summary>
public interface IFormInput : IComponent
{
    /// <summary>The label the visitor sees. Every input that asks for an answer needs one in each language.</summary>
    string Label => "";

    /// <summary>An optional help text shown with the input.</summary>
    string? HelpText => null;

    /// <summary>
    /// Whether a visitor must answer the input. Shared by every language, so a site's own input must mark its
    /// <c>Required</c> property with <c>[Invariant]</c>.
    /// </summary>
    bool Required => false;

    /// <summary>
    /// The input's name for integrations, unique in the form and used as the CSV header. Optional and shared by every
    /// language, so a site's own input must mark its <c>Name</c> property with <c>[Invariant]</c>.
    /// </summary>
    string? Name => null;

    /// <summary>
    /// Checks the visitor's answer and gives a message in the visitor's language, or null when the answer is
    /// acceptable. A site's own input implements this for its own rules.
    /// </summary>
    string? Check(FormAnswer answer, FormCheckContext context) => null;
}

/// <summary>
/// A form an editor builds. It is an entry of its own: pages refer to it, and its inputs are a matched list, the same
/// items in every language with their own texts.
/// </summary>
[Entry("form"), Localized]
public sealed record FormEntry : IEntry
{
    /// <summary>The form's title, shown in listings and the admin.</summary>
    [Title]
    public required string Title { get; init; }

    /// <summary>The inputs and texts, in order. The items are kept alike in every language.</summary>
    [Matched]
    public Components<IFormInput> Inputs { get; init; } = [];

    /// <summary>The text on the send button.</summary>
    public required string SubmitText { get; init; }

    /// <summary>
    /// What is shown in the form's place after sending, when no page is chosen. Optional when a page after sending
    /// is set; a publish needs a message or a page.
    /// </summary>
    public string? SuccessMessage { get; init; }

    /// <summary>A page on the same site to go to after sending; when set, the visitor goes there instead of seeing the message.</summary>
    public Ref<IPage>? SuccessPage { get; init; }

    /// <summary>How many days submissions are kept. Null uses the host's default.</summary>
    [Invariant]
    public int? RetentionDays { get; init; }
}

/// <summary>An option of a choice input. Its item key is the value a submission holds.</summary>
[Component("formOption")]
public sealed record FormOption : IComponent
{
    /// <summary>The text the visitor sees for this option.</summary>
    public required string Label { get; init; }
}

/// <summary>A single line of text.</summary>
[Component("formShortTextInput")]
public sealed record ShortTextInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public int? MinLength { get; init; }

    [Invariant]
    public int? MaxLength { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckText(this, answer, context);
}

/// <summary>Several lines of text.</summary>
[Component("formLongTextInput")]
public sealed record LongTextInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public int? MinLength { get; init; }

    [Invariant]
    public int? MaxLength { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckText(this, answer, context);
}

/// <summary>An email address.</summary>
[Component("formEmailInput")]
public sealed record EmailInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public int? MinLength { get; init; }

    [Invariant]
    public int? MaxLength { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckEmail(this, answer, context);
}

/// <summary>A phone number.</summary>
[Component("formPhoneInput")]
public sealed record PhoneInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public int? MinLength { get; init; }

    [Invariant]
    public int? MaxLength { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckPhone(this, answer, context);
}

/// <summary>A number.</summary>
[Component("formNumberInput")]
public sealed record NumberInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public double? Min { get; init; }

    [Invariant]
    public double? Max { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckNumber(this, answer, context);
}

/// <summary>A date, written as YYYY-MM-DD.</summary>
[Component("formDateInput")]
public sealed record DateInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    [Invariant]
    public DateOnly? Min { get; init; }

    [Invariant]
    public DateOnly? Max { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckDate(this, answer, context);
}

/// <summary>One choice among the options.</summary>
[Component("formChoiceInput")]
public sealed record ChoiceInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public Components<FormOption> Options { get; init; } = [];

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckChoice(this, answer, context);
}

/// <summary>Several choices among the options.</summary>
[Component("formMultipleChoiceInput")]
public sealed record MultipleChoiceInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public Components<FormOption> Options { get; init; } = [];

    [Invariant]
    public int? MinChoices { get; init; }

    [Invariant]
    public int? MaxChoices { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckMultipleChoice(this, answer, context);
}

/// <summary>A checkbox the visitor ticks, with its label as the text they agree to.</summary>
[Component("formCheckboxInput")]
public sealed record CheckboxInput : IFormInput
{
    public required string Label { get; init; }

    public string? HelpText { get; init; }

    [Invariant]
    public bool Required { get; init; }

    [Invariant]
    public string? Name { get; init; }

    public string? Check(FormAnswer answer, FormCheckContext context) => FormInputRules.CheckCheckbox(this, answer, context);
}

/// <summary>Rich text shown between the inputs. It asks for no answer.</summary>
[Component("formRichTextInput")]
public sealed record RichTextInput : IFormInput
{
    /// <summary>The text shown to the visitor.</summary>
    public required RichText Text { get; init; }

    /// <summary>Rich text asks for no answer.</summary>
    public string? Check(FormAnswer answer, FormCheckContext context) => null;
}
