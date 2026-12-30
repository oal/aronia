using System.Globalization;
using System.Text;
using Aronia.Content;

namespace Aronia.Forms;

/// <summary>The built-in limits of the form inputs, and the checks of a form's own settings.</summary>
public static class FormLimits
{
    /// <summary>The longest answer a short text input takes when the editor sets no limit.</summary>
    public const int ShortTextMaxLength = 500;

    /// <summary>The longest answer a long text input takes when the editor sets no limit.</summary>
    public const int LongTextMaxLength = 10_000;

    /// <summary>The longest email address a submission takes.</summary>
    public const int EmailMaxLength = 254;

    /// <summary>The longest phone number text a submission takes.</summary>
    public const int PhoneMaxLength = 32;

    /// <summary>The fewest digits a phone number needs.</summary>
    public const int PhoneMinDigits = 5;

    /// <summary>The most digits a phone number may have (E.164's limit).</summary>
    public const int PhoneMaxDigits = 15;
}

/// <summary>
/// A check for an answer to a form input, kept apart from the input's own type. A site adds its own input with a
/// record that implements <see cref="IFormInput"/>, and adds its check with
/// <c>cms.AddFormInputCheck&lt;TCheck&gt;()</c>, or overrides <see cref="IFormInput.Check"/> on the record.
/// </summary>
public interface IFormInputCheck
{
    /// <summary>
    /// Gets the input and the visitor's answer, and returns a message in English and Norwegian, or null when the
    /// answer is acceptable.
    /// </summary>
    LocalizedText? Check(IFormInput input, string? answer);

    /// <summary>
    /// Gets the input and the chosen option keys of an input with several choices, and returns a message in English
    /// and Norwegian, or null when they are acceptable.
    /// </summary>
    LocalizedText? CheckChoices(IFormInput input, IReadOnlyList<string> answers) => null;
}

/// <summary>
/// Runs a form input's own check and the checks a site registered with <c>cms.AddFormInputCheck&lt;TCheck&gt;()</c>.
/// Pull request 3 of the forms work resolves this service when a visitor sends.
/// </summary>
public sealed class FormInputChecker(IEnumerable<IFormInputCheck> checks)
{
    private readonly IFormInputCheck[] _checks = [.. checks];

    /// <summary>Checks one answer and returns the first message found, or null.</summary>
    public LocalizedText? Check(IFormInput input, string? answer)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (FormInputChecks.Check(input, answer) is { } own)
        {
            return own;
        }
        if (input is IFormInputCheck self && self.Check(input, answer) is { } fromSelf)
        {
            return fromSelf;
        }
        foreach (var check in _checks)
        {
            if (check.Check(input, answer) is { } message)
            {
                return message;
            }
        }
        return null;
    }

    /// <summary>Checks several chosen option keys and returns the first message found, or null.</summary>
    public LocalizedText? CheckChoices(IFormInput input, IReadOnlyList<string> answers)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(answers);
        if (FormInputChecks.CheckChoices(input, answers) is { } own)
        {
            return own;
        }
        if (input is IFormInputCheck self && self.CheckChoices(input, answers) is { } fromSelf)
        {
            return fromSelf;
        }
        foreach (var check in _checks)
        {
            if (check.CheckChoices(input, answers) is { } message)
            {
                return message;
            }
        }
        return null;
    }

    /// <summary>The message in the visitor's language, or null when the answer is acceptable.</summary>
    public string? CheckMessage(IFormInput input, string? answer, string? locale) =>
        FormMessages.InLanguage(Check(input, answer), locale);
}

/// <summary>
/// The messages for visitors, in English and Norwegian. A site that adds another language can choose the text itself
/// in its own <see cref="IFormInputCheck"/>.
/// </summary>
public static class FormMessages
{
    /// <summary>The text in the visitor's language, or null when there is no message.</summary>
    public static string? InLanguage(LocalizedText? message, string? locale)
    {
        if (message is null)
        {
            return null;
        }
        var language = locale?.Split('-', '_')[0] ?? "";
        return language.Equals("nb", StringComparison.OrdinalIgnoreCase) || language.Equals("no", StringComparison.OrdinalIgnoreCase)
            || language.Equals("nn", StringComparison.OrdinalIgnoreCase)
            ? message.Nb
            : message.En;
    }
}

/// <summary>The static entry points of the built-in input checks, shared with the input records' own checks.</summary>
public static class FormInputChecks
{
    internal static readonly LocalizedText RequiredText = new("This field is required.", "Dette feltet er obligatorisk.");
    private static readonly LocalizedText EmailText = new("Enter a valid email address.", "Skriv inn en gyldig e-postadresse.");
    private static readonly LocalizedText PhoneText = new("Enter a valid phone number.", "Skriv inn et gyldig telefonnummer.");
    private static readonly LocalizedText NumberText = new("Enter a number.", "Skriv inn et tall.");
    private static readonly LocalizedText DateText = new("Enter a date as YYYY-MM-DD.", "Skriv inn en dato som ÅÅÅÅ-MM-DD.");
    private static readonly LocalizedText ChoiceText = new("Choose one of the options.", "Velg ett av alternativene.");
    private static readonly LocalizedText ChoicesText = new("Choose only from the options.", "Velg bare blant alternativene.");
    private static readonly LocalizedText CheckboxText = new("You must tick this box.", "Du må krysse av dette feltet.");

    /// <summary>Checks one answer: a required input refuses an empty or whitespace answer, then the input's own check runs.</summary>
    public static LocalizedText? Check(IFormInput input, string? answer)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Required && string.IsNullOrWhiteSpace(answer))
        {
            return RequiredText;
        }
        return input.Check(answer);
    }

    /// <summary>Checks several chosen option keys: a required input refuses none, then the input's own check runs.</summary>
    public static LocalizedText? CheckChoices(IFormInput input, IReadOnlyList<string> answers)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(answers);
        if (input.Required && !answers.Any(a => !string.IsNullOrWhiteSpace(a)))
        {
            return RequiredText;
        }
        return input.CheckChoices(answers);
    }

    internal static LocalizedText? CheckShortText(ShortTextInput input, string? answer) =>
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.ShortTextMaxLength, answer);

    internal static LocalizedText? CheckLongText(LongTextInput input, string? answer) =>
        CheckText(input.Required, input.MinLength, input.MaxLength, FormLimits.LongTextMaxLength, answer);

    internal static LocalizedText? CheckEmail(EmailInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        if (HasControl(answer!))
        {
            return EmailText;
        }
        var text = answer!.Trim();
        if (MaxLengthProblem(input.MaxLength, FormLimits.EmailMaxLength, text) is { } tooLong)
        {
            return tooLong;
        }
        if (MinLengthProblem(input.MinLength, text) is { } tooShort)
        {
            return tooShort;
        }
        return FieldValues.FormatProblem(TextFormats.Email, text) is null ? null : EmailText;
    }

    internal static LocalizedText? CheckPhone(PhoneInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        if (HasControl(answer!))
        {
            return PhoneText;
        }
        var text = answer!.Trim();
        if (MaxLengthProblem(input.MaxLength, FormLimits.PhoneMaxLength, text) is { } tooLong)
        {
            return tooLong;
        }
        if (MinLengthProblem(input.MinLength, text) is { } tooShort)
        {
            return tooShort;
        }
        if (!IsPhoneNumber(text))
        {
            return PhoneText;
        }
        return null;
    }

    internal static LocalizedText? CheckNumber(NumberInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        var text = answer!.Trim();
        if (HasControl(text) || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
        {
            return NumberText;
        }
        return NumberRangeText(number, input.Min, input.Max);
    }

    internal static LocalizedText? CheckDate(DateInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        var text = answer!.Trim();
        if (HasControl(text) || !DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return DateText;
        }
        return DateRangeText(date, input.Min, input.Max);
    }

    internal static LocalizedText? CheckChoice(ChoiceInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        var chosen = answer!.Trim();
        return OptionKeys(input.Options).Contains(chosen, StringComparer.Ordinal) ? null : ChoiceText;
    }

    internal static LocalizedText? CheckMultipleChoice(MultipleChoiceInput input, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return input.Required ? RequiredText : null;
        }
        var keys = answer!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return CheckMultipleChoice(input, keys);
    }

    internal static LocalizedText? CheckMultipleChoice(MultipleChoiceInput input, IReadOnlyList<string> answers)
    {
        var keys = answers.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0)
        {
            return input.Required ? RequiredText : null;
        }
        var allowed = OptionKeys(input.Options);
        if (keys.Any(k => !allowed.Contains(k, StringComparer.Ordinal)))
        {
            return ChoicesText;
        }
        if (input.MinChoices is { } min && keys.Length < min)
        {
            return new LocalizedText($"Choose at least {min}.", $"Velg minst {min}.");
        }
        if (input.MaxChoices is { } max && keys.Length > max)
        {
            return new LocalizedText($"Choose at most {max}.", $"Velg høyst {max}.");
        }
        return null;
    }

    internal static LocalizedText? CheckBox(CheckboxInput input, string? answer)
    {
        if (!input.Required)
        {
            return null;
        }
        var text = answer?.Trim().ToLowerInvariant() ?? "";
        return text.Length == 0 || text is "false" or "0" or "off" or "no" or "unchecked" ? CheckboxText : null;
    }

    private static HashSet<string> OptionKeys(Components<FormOption> options)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (!string.IsNullOrEmpty(option.Key))
            {
                keys.Add(option.Key);
            }
        }
        return keys;
    }

    private static LocalizedText? CheckText(bool required, int? min, int? max, int defaultMax, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return required ? RequiredText : null;
        }
        var text = answer;
        var length = new StringInfo(text).LengthInTextElements;
        var limit = max is > 0 ? max.Value : defaultMax;
        if (length > limit)
        {
            return new LocalizedText($"Use at most {limit} characters.", $"Bruk høyst {limit} tegn.");
        }
        if (min is > 0 && length < min.Value)
        {
            return new LocalizedText($"Use at least {min.Value} characters.", $"Bruk minst {min.Value} tegn.");
        }
        return null;
    }

    private static LocalizedText? MinLengthProblem(int? min, string text) =>
        min is > 0 && new StringInfo(text).LengthInTextElements < min.Value
            ? new LocalizedText($"Use at least {min.Value} characters.", $"Bruk minst {min.Value} tegn.")
            : null;

    private static LocalizedText? MaxLengthProblem(int? max, int defaultMax, string text)
    {
        var limit = max is > 0 ? max.Value : defaultMax;
        return new StringInfo(text).LengthInTextElements > limit
            ? new LocalizedText($"Use at most {limit} characters.", $"Bruk høyst {limit} tegn.")
            : null;
    }

    private static LocalizedText? NumberRangeText(double number, double? min, double? max)
    {
        if (min is { } least && max is { } most && (number < least || number > most))
        {
            return new LocalizedText($"Enter a number from {Invariant(least)} to {Invariant(most)}.",
                $"Skriv inn et tall fra {Invariant(least)} til {Invariant(most)}.");
        }
        if (min is { } onlyMin && number < onlyMin)
        {
            return new LocalizedText($"Enter a number of at least {Invariant(onlyMin)}.", $"Skriv inn et tall som er minst {Invariant(onlyMin)}.");
        }
        if (max is { } onlyMax && number > onlyMax)
        {
            return new LocalizedText($"Enter a number of at most {Invariant(onlyMax)}.", $"Skriv inn et tall som høyst {Invariant(onlyMax)}.");
        }
        return null;
    }

    private static LocalizedText? DateRangeText(DateOnly date, DateOnly? min, DateOnly? max)
    {
        if (min is { } least && max is { } most && (date < least || date > most))
        {
            return new LocalizedText($"Enter a date from {InvariantDate(least)} to {InvariantDate(most)}.",
                $"Skriv inn en dato fra {InvariantDate(least)} til {InvariantDate(most)}.");
        }
        if (min is { } onlyMin && date < onlyMin)
        {
            return new LocalizedText($"Enter a date on or after {InvariantDate(onlyMin)}.", $"Skriv inn en dato fra og med {InvariantDate(onlyMin)}.");
        }
        if (max is { } onlyMax && date > onlyMax)
        {
            return new LocalizedText($"Enter a date on or before {InvariantDate(onlyMax)}.", $"Skriv inn en dato til og med {InvariantDate(onlyMax)}.");
        }
        return null;
    }

    private static bool IsPhoneNumber(string text)
    {
        var digits = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsAsciiDigit(c))
            {
                digits++;
            }
            else if (c == '+' && i == 0 && text.IndexOf('+', 1) < 0)
            {
                continue;
            }
            else if (c is ' ' or '-' or '.' or '(' or ')')
            {
                continue;
            }
            else
            {
                return false;
            }
        }
        return digits is >= FormLimits.PhoneMinDigits and <= FormLimits.PhoneMaxDigits;
    }

    private static bool HasControl(string text) => text.Any(char.IsControl);

    private static string Invariant(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static string InvariantDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
