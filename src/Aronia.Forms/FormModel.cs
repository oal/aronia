using Aronia;

[assembly: ContentPackage("form")]

namespace Aronia.Forms;

/// <summary>
/// A component in a form that asks for one thing, such as an email address or a choice. A site adds its own
/// input with a record that implements this interface, and its check in C# (see <see cref="IFormInputCheck"/>).
/// </summary>
public interface IFormInput : IComponent
{
    /// <summary>The label the visitor sees. Every input that asks for an answer needs one in each language.</summary>
    string Label => "";

    /// <summary>An optional help text shown with the input.</summary>
    string? HelpText => null;

    /// <summary>Whether a visitor must answer the input. Shared by every language.</summary>
    bool Required => false;

    /// <summary>The input's name for integrations, unique in the form and used as the CSV header. Optional and shared by every language.</summary>
    string? Name => null;

    /// <summary>
    /// Checks one answer and returns a message in English and Norwegian, or null when the answer is acceptable.
    /// </summary>
    LocalizedText? Check(string? answer) => null;

    /// <summary>
    /// Checks several chosen option keys and returns a message in English and Norwegian, or null when they are
    /// acceptable.
    /// </summary>
    LocalizedText? CheckChoices(IReadOnlyList<string> answers) => null;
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

    /// <summary>What is shown in the form's place after sending, when no page is chosen.</summary>
    public required string SuccessMessage { get; init; }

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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckShortText(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckLongText(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckEmail(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckPhone(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckNumber(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckDate(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckChoice(this, answer);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckMultipleChoice(this, answer);

    public LocalizedText? CheckChoices(IReadOnlyList<string> answers) => FormInputChecks.CheckMultipleChoice(this, answers);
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

    public LocalizedText? Check(string? answer) => FormInputChecks.CheckBox(this, answer);
}

/// <summary>Rich text shown between the inputs. It asks for no answer.</summary>
[Component("formRichTextInput")]
public sealed record RichTextInput : IFormInput
{
    /// <summary>The text shown to the visitor.</summary>
    public required RichText Text { get; init; }

    /// <summary>Rich text asks for no answer.</summary>
    public LocalizedText? Check(string? answer) => null;

    /// <summary>Rich text asks for no answer.</summary>
    public LocalizedText? CheckChoices(IReadOnlyList<string> answers) => null;
}
