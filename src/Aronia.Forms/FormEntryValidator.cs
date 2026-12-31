using System.Globalization;
using Aronia.Content;
using Aronia.Reading;

namespace Aronia.Forms;

/// <summary>
/// The publish checks of a form: each input's settings agree with each other, a choice has options and the inputs'
/// names for integrations are unique in the form. The built-in inputs' own checks of an answer are in
/// <see cref="FormInputChecker"/>.
/// </summary>
internal sealed class FormEntryValidator : IValidator<FormEntry>
{
    public IEnumerable<ValidationProblem> Validate(FormEntry value, ValidationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(context.Site))
        {
            yield return Problem("/site",
                "The form must belong to a site",
                "Skjemaet må tilhøre et nettsted",
                "A shared form belongs to no site, so its submissions, recipients and page after sending have nowhere to belong.",
                "Create the form in a site.");
        }
        if (string.IsNullOrWhiteSpace(value.Title))
        {
            yield return Problem("/fields/title",
                "Form title is required",
                "Skjemaets tittel er obligatorisk",
                "Write a title for the form.",
                "Give the form a title before publishing.");
        }
        if (string.IsNullOrWhiteSpace(value.SubmitText))
        {
            yield return Problem("/fields/submitText",
                "The button needs text",
                "Knappen trenger tekst",
                "Write the text on the send button.",
                "Give the button a text before publishing.");
        }
        if (string.IsNullOrWhiteSpace(value.SuccessMessage) && value.SuccessPage is null)
        {
            yield return Problem("/fields/successMessage",
                "A message or a page after sending is required",
                "En melding eller en side etter sending er nødvendig",
                "Write what the visitor sees after sending, or choose a page to go to.",
                "Write a message or choose a page before publishing.");
        }
        if (value.RetentionDays is <= 0)
        {
            yield return Problem("/fields/retentionDays",
                "Days to keep submissions must be at least 1",
                "Dager innsendinger beholdes må være minst 1",
                $"The form keeps submissions for {value.RetentionDays.Value.ToString(CultureInfo.InvariantCulture)} days.",
                "Leave the field empty to use the host's default, or enter 1 or more days.");
        }
        if (!value.Inputs.Any(component => component.Value is not null and not RichTextInput))
        {
            yield return Problem("/fields/inputs",
                "The form needs at least one input that asks something",
                "Skjemaet trenger minst én inndata som spør om noe",
                "A form with no inputs, or only rich text, asks the visitor nothing.",
                "Add an input, such as a short text, an email address or a choice.");
        }

        var firstByName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < value.Inputs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = value.Inputs[i].Value;
            if (input is null)
            {
                continue;
            }
            var prefix = $"/fields/inputs/{i}/fields";
            if (input is not RichTextInput)
            {
                foreach (var problem in LabelProblems(input.Label, prefix))
                {
                    yield return problem;
                }
            }
            if (!string.IsNullOrEmpty(input.Name))
            {
                var name = input.Name;
                if (name.Any(char.IsControl))
                {
                    yield return Problem($"{prefix}/name",
                        "The name for integrations can't have control characters",
                        "Navnet for integrasjoner kan ikke ha kontrolltegn",
                        "The name for integrations has a control character.",
                        "Remove the control character from the name.");
                }
                if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
                {
                    yield return Problem($"{prefix}/name",
                        "The name for integrations can't start or end with a space",
                        "Navnet for integrasjoner kan ikke starte eller slutte med mellomrom",
                        $"The name for integrations is '{name}'.",
                        "Remove the spaces at the start or end of the name.");
                }
                if (firstByName.TryGetValue(name, out var first))
                {
                    yield return Problem($"{prefix}/name",
                        "Each input's name for integrations must be unique",
                        "Hvert inndatas navn for integrasjoner må være unikt",
                        $"The name '{name}' is already used by input {first + 1}.",
                        "Give each input its own name, or leave the name empty.");
                }
                else
                {
                    firstByName[name] = i;
                }
            }
            foreach (var problem in CheckInput(input, prefix))
            {
                yield return problem;
            }
        }
    }

    private static IEnumerable<ValidationProblem> CheckInput(IFormInput input, string prefix)
    {
        switch (input)
        {
            case ShortTextInput text:
                foreach (var problem in TextLengthProblems(text.MinLength, text.MaxLength, FormLimits.ShortTextMaxLength, FormLimits.MaxValueLength, prefix))
                {
                    yield return problem;
                }
                break;
            case LongTextInput text:
                foreach (var problem in TextLengthProblems(text.MinLength, text.MaxLength, FormLimits.LongTextMaxLength, FormLimits.MaxValueLength, prefix))
                {
                    yield return problem;
                }
                break;
            case NumberInput number:
                if (number.Min is { } min && number.Max is { } max && min > max)
                {
                    yield return Problem($"{prefix}/min",
                        "The smallest value is above the largest",
                        "Den minste verdien er høyere enn den største",
                        $"The smallest value is {min.ToString(CultureInfo.InvariantCulture)} and the largest is {max.ToString(CultureInfo.InvariantCulture)}.",
                        "Lower the smallest value or raise the largest value.");
                }
                break;
            case DateInput date:
                if (date.Min is { } earliest && date.Max is { } latest && earliest > latest)
                {
                    yield return Problem($"{prefix}/min",
                        "The earliest date is after the latest",
                        "Den tidligste datoen er etter den seneste",
                        $"The earliest date is {Date(earliest)} and the latest is {Date(latest)}.",
                        "Move the earliest date back or the latest date forward.");
                }
                break;
            case ChoiceInput choice:
                foreach (var problem in OptionProblems(choice.Options, prefix))
                {
                    yield return problem;
                }
                break;
            case MultipleChoiceInput choices:
                foreach (var problem in OptionProblems(choices.Options, prefix))
                {
                    yield return problem;
                }
                foreach (var problem in ChoiceCountProblems(choices, prefix))
                {
                    yield return problem;
                }
                break;
            case RichTextInput rich:
                if (rich.Text is not { } richText || string.IsNullOrWhiteSpace(richText.ToPlainText()))
                {
                    yield return Problem($"{prefix}/text",
                        "The rich text is empty",
                        "Rikteksten er tom",
                        "A rich text between inputs needs text in each language.",
                        "Write the text, or remove it from the form.");
                }
                break;
        }
    }

    private static IEnumerable<ValidationProblem> LabelProblems(string label, string prefix)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            yield return Problem($"{prefix}/label",
                "The input's label is required",
                "Inndataens etikett er obligatorisk",
                "The label is empty, or holds only spaces.",
                "Write the label the visitor sees.");
        }
    }

    private static IEnumerable<ValidationProblem> TextLengthProblems(int? min, int? max, int builtInMax, int hardMax, string prefix)
    {
        if (min is < 0)
        {
            yield return Problem($"{prefix}/minLength",
                "The shortest length can't be negative",
                "Den korteste lengden kan ikke være negativ",
                $"The shortest length is {min.Value.ToString(CultureInfo.InvariantCulture)}.",
                "Enter 0 or more, or leave it empty.");
        }
        if (max is <= 0)
        {
            yield return Problem($"{prefix}/maxLength",
                "The longest length must be at least 1",
                "Den lengste lengden må være minst 1",
                $"The longest length is {max!.Value.ToString(CultureInfo.InvariantCulture)}.",
                "Enter 1 or more, or leave it empty to use the built-in limit.");
        }
        if (max is { } over && over > hardMax)
        {
            yield return Problem($"{prefix}/maxLength",
                $"The longest length can't be more than {hardMax}",
                $"Den lengste lengden kan ikke være mer enn {hardMax}",
                $"An answer holds at most {hardMax} UTF-16 code units, and the longest length is {over.ToString(CultureInfo.InvariantCulture)}.",
                $"Set the longest length to {hardMax} or less, or leave it empty.");
        }
        var effective = Math.Min(max is > 0 ? max.Value : builtInMax, hardMax);
        if (min is { } least && least > effective)
        {
            yield return Problem($"{prefix}/minLength",
                "The shortest length is longer than the longest",
                "Den korteste lengden er lengre enn den lengste",
                $"The shortest length is {least.ToString(CultureInfo.InvariantCulture)} and the longest is {effective.ToString(CultureInfo.InvariantCulture)}.",
                "Lower the shortest length or raise the longest length.");
        }
    }

    private static IEnumerable<ValidationProblem> OptionProblems(Components<FormOption> options, string prefix)
    {
        if (options.Count == 0)
        {
            yield return Problem($"{prefix}/options",
                "A choice needs at least one option",
                "Et valg trenger minst ett alternativ",
                "A choice input has no options for the visitor to choose from.",
                "Add at least one option, with its label in each language.");
            yield break;
        }
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i].Value;
            if (option is not null && string.IsNullOrWhiteSpace(option.Label))
            {
                yield return Problem($"{prefix}/options/{i}/fields/label",
                    "The option's label is required",
                    "Alternativets etikett er obligatorisk",
                    "The option's label is empty, or holds only spaces.",
                    "Write the text the visitor sees for this option.");
            }
        }
    }

    private static IEnumerable<ValidationProblem> ChoiceCountProblems(MultipleChoiceInput input, string prefix)
    {
        var count = input.Options.Count;
        if (input.MinChoices is < 0)
        {
            yield return Problem($"{prefix}/minChoices",
                "The fewest choices can't be negative",
                "Det minste antallet valg kan ikke være negativt",
                $"The fewest choices is {input.MinChoices.Value.ToString(CultureInfo.InvariantCulture)}.",
                "Enter 0 or more, or leave it empty.");
        }
        if (input.MaxChoices is <= 0)
        {
            yield return Problem($"{prefix}/maxChoices",
                "The most choices must be at least 1",
                "Det største antallet valg må være minst 1",
                $"The most choices is {input.MaxChoices.Value.ToString(CultureInfo.InvariantCulture)}.",
                "Enter 1 or more, or leave it empty.");
        }
        if (input.MinChoices is { } min && input.MaxChoices is { } max && min > max)
        {
            yield return Problem($"{prefix}/minChoices",
                "The fewest choices is more than the most",
                "Det minste antallet valg er mer enn det største",
                $"The fewest choices is {min.ToString(CultureInfo.InvariantCulture)} and the most is {max.ToString(CultureInfo.InvariantCulture)}.",
                "Lower the fewest choices or raise the most.");
        }
        if (count > 0 && input.MinChoices is { } least && least > count)
        {
            yield return Problem($"{prefix}/minChoices",
                "The fewest choices is more than the options",
                "Det minste antallet valg er mer enn antallet alternativer",
                $"The fewest choices is {least.ToString(CultureInfo.InvariantCulture)} and there are {count.ToString(CultureInfo.InvariantCulture)} options.",
                "Lower the fewest choices or add more options.");
        }
    }

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static ValidationProblem Problem(string pointer, string en, string nb, string detail, string hint) =>
        new(pointer, new LocalizedText(en, nb)) { Detail = detail, Hint = hint };
}
